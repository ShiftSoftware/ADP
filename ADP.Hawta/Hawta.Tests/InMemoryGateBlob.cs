using Azure;

namespace ShiftSoftware.ADP.Hawta.Tests;

/// <summary>
/// The gate's blob with Azure's lease rules: one lease at a time; a lease that is not renewed ends after a
/// minute; a write needs the current lease and the current ETag.
/// </summary>
internal sealed class GateBlob(TimeProvider clock)
{
    private Session? holder;
    private DateTimeOffset leasedUntil;
    private int version;
    private int renewalsToFail;
    private bool renewalsStopped;
    private bool holdTheNextWrite;
    private Action? heldWrite;
    private bool heldWriteArrivesAfterTheNextRead;

    public BinaryData Content { get; private set; } = BinaryData.FromString("");
    public ETag ETag { get; private set; } = new("\"0\"");
    public bool IsNew => Content.ToMemory().IsEmpty;
    public bool IsLeased => holder is not null && clock.GetUtcNow() < leasedUntil;
    public int Renewals { get; private set; }
    public bool FailTheNextWrite { get; set; }
    public bool LoseTheNextWriteAnswer { get; set; }

    /// <summary>The write lands and its answer is lost. The client sends it again, and that one is refused.</summary>
    public bool RefuseTheNextWriteAfterItLanded { get; set; }

    public WriteGateMarker Marker
    {
        get => WriteGateMarkerCodec.Parse(Content);
        set => Set(WriteGateMarkerCodec.Active(value.HolderId!, value.UpdatedAtUtc!.Value, value.SilentEnds));
    }

    /// <summary>How many leases were taken.</summary>
    public int Leases { get; private set; }

    public Session? TryLease()
    {
        if (IsLeased)
            return null;
        Leases++;
        leasedUntil = clock.GetUtcNow() + TimeSpan.FromSeconds(60);
        renewalsStopped = false;
        return holder = new Session(this);
    }

    public void StopRenewing() => renewalsStopped = true;

    public void FailRenewals(int count)
    {
        renewalsToFail = count;
        Renewals = 0;
    }

    public void HoldTheNextWrite() => holdTheNextWrite = true;

    public void LetTheHeldWriteArrive() => heldWrite!();

    /// <summary>The held write arrives right after its sender has looked which marker is there.</summary>
    public void LetTheHeldWriteArriveAfterTheNextRead() => heldWriteArrivesAfterTheNextRead = true;

    public void Delete()
    {
        holder = null;
        Set(BinaryData.FromString(""));
    }

    private void Set(BinaryData content)
    {
        Content = content;
        ETag = new ETag($"\"{++version}\"");
    }

    public sealed class Session(GateBlob blob) : IWriteGateLeaseSession
    {
        public string LeaseId { get; } = Guid.NewGuid().ToString();

        public Task<WriteGateMarkerSnapshot> ReadMarkerAsync(CancellationToken cancellationToken)
        {
            var marker = new WriteGateMarkerSnapshot(blob.Content, blob.ETag);
            if (blob.heldWriteArrivesAfterTheNextRead)
            {
                blob.heldWriteArrivesAfterTheNextRead = false;
                blob.LetTheHeldWriteArrive();
            }

            return Task.FromResult(marker);
        }

        public Task<ETag> WriteMarkerAsync(BinaryData content, ETag expectedETag, CancellationToken cancellationToken)
        {
            if (blob.FailTheNextWrite)
            {
                blob.FailTheNextWrite = false;
                throw new RequestFailedException(503, "Injected failure of a marker write.");
            }

            if (blob.holdTheNextWrite)
            {
                // The request is on its way. Its sender stops waiting, and later it arrives all the same.
                blob.holdTheNextWrite = false;
                blob.heldWrite = () => Arrive(content, expectedETag);
                throw new TimeoutException("Injected: no answer.");
            }

            var written = Arrive(content, expectedETag);
            if (blob.LoseTheNextWriteAnswer)
            {
                blob.LoseTheNextWriteAnswer = false;
                throw new RequestFailedException(0, "Injected: the write landed, and its answer is lost.");
            }

            if (blob.RefuseTheNextWriteAfterItLanded && written is not null)
            {
                blob.RefuseTheNextWriteAfterItLanded = false;
                written = Arrive(content, expectedETag);
            }

            return Task.FromResult(written ?? throw new RequestFailedException(412, "The lease or the ETag is not current."));
        }

        private ETag? Arrive(BinaryData content, ETag expectedETag)
        {
            if (blob.holder != this || !blob.IsLeased || blob.ETag != expectedETag)
                return null;
            blob.Set(content);
            return blob.ETag;
        }

        public Task RenewAsync(CancellationToken cancellationToken)
        {
            blob.Renewals++;
            if (blob.renewalsToFail > 0)
            {
                blob.renewalsToFail--;
                throw new RequestFailedException(503, "Injected failure of a renewal.");
            }

            if (blob.holder != this || blob.renewalsStopped)
                throw new RequestFailedException(409, "The lease is not current.");
            blob.leasedUntil = blob.Now + TimeSpan.FromSeconds(60);
            return Task.CompletedTask;
        }

        public Task ReleaseAsync(CancellationToken cancellationToken)
        {
            if (blob.holder != this)
                throw new RequestFailedException(409, "The lease is not current.");
            blob.holder = null;
            return Task.CompletedTask;
        }
    }

    private DateTimeOffset Now => clock.GetUtcNow();
}
