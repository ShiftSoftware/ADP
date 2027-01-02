using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ShiftSoftware.ADP.Hawta;

public sealed class SnapshotWriteGateOptions
{
    /// <summary>Azure Storage connection string. Locally: Azurite (<c>UseDevelopmentStorage=true</c>) — the identical code path.</summary>
    public required string ConnectionString { get; init; }

    public string ContainerName { get; init; } = "hawta-write-gate";

    /// <summary>
    /// The gate blob's name — one gate per snapshot estate (write DB + publish directory +
    /// Cosmos writer role). Typically the snapshot name.
    /// </summary>
    public required string GateName { get; init; }

    /// <summary>
    /// Azure allows 15–60 s. A crashed holder's lease expires so an operator can recover it;
    /// the durable active marker still prevents automatic takeover after an unclean exit.
    /// </summary>
    public TimeSpan LeaseDuration { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>How often the held lease renews. Must be well under <see cref="LeaseDuration"/>.</summary>
    public TimeSpan RenewInterval { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>Injectable monotonic clock for deterministic lease-fence tests.</summary>
    internal TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    private readonly TimeSpan? handoffOperationTimeout;

    /// <summary>
    /// Bounds the complete renewal-stop, clean-marker, and release shutdown sequence. When not set:
    /// 30 s, but at most half of <see cref="LeaseDuration"/>. A whole process can pause for several
    /// seconds (a long garbage collection, no free CPU), and a hand-off cut short by such a pause leaves
    /// the marker active.
    /// </summary>
    public TimeSpan HandoffOperationTimeout
    {
        get => handoffOperationTimeout ?? DefaultHandoffOperationTimeout(LeaseDuration);
        init => handoffOperationTimeout = value;
    }

    /// <summary>
    /// How many times in a row this process may take back a gate that one of its own holders left
    /// active after its work had stopped (<see cref="WriteGateLease.ConfirmWorkStopped"/>), without a
    /// clean hand-off in between. Zero switches taking back off: every active marker is then refused.
    /// </summary>
    public int MaxSelfRecoveriesInARow { get; init; } = 3;

    /// <summary>
    /// Lets this process go on by itself after a silent end: a holder ended without handing the gate back,
    /// so the marker still says active. This process takes the gate over when it has held the free lease
    /// once and the marker has not changed for this long since. The old holder lost its lease before that,
    /// so it can neither renew it nor write the marker any more.
    ///
    /// <para>Null, the default: nobody takes over, and a person must reset the marker. At least 5 minutes,
    /// because everything the old holder sent before it noticed that it lost the gate must have ended by
    /// then. A host that sets this must therefore give every send a time limit well below it.</para>
    /// </summary>
    public TimeSpan? TakeOverAfter { get; init; }

    /// <summary>
    /// The silent end, counted over 24 hours, after which nobody takes over any more. Work that ends the
    /// process every time must not run again and again: a person finds the cause, then deletes the marker
    /// blob, which also starts the count again. Used only with <see cref="TakeOverAfter"/>.
    /// </summary>
    public int MaxSilentEndsIn24Hours { get; init; } = 5;

    /// <summary>The least <see cref="TakeOverAfter"/>. Tests with real leases shorten it.</summary>
    internal TimeSpan MinimumTakeOverAfter { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Tests only: what this process remembers about a gate is kept per tag, so two callers in one test
    /// process can act as two processes.
    /// </summary>
    internal string? ProcessTag { get; init; }

    /// <summary>Tests only: takes the lease of a gate blob that is not in Azure Storage. Null when another holder has it.</summary>
    internal Func<CancellationToken, Task<AcquiredWriteGateLease?>>? AcquireLease { get; init; }

    internal static TimeSpan DefaultHandoffOperationTimeout(TimeSpan leaseDuration) =>
        TimeSpan.FromTicks(Math.Min(TimeSpan.FromSeconds(30).Ticks, leaseDuration.Ticks / 2));
}

/// <summary>
/// The single-writer guard: a blob lease that makes any accidental second agent instance
/// (scale-out drift, slot-swap warm-up overlap, a dev machine pointed at production) fail
/// loudly instead of corrupting the publish directory or double-writing Cosmos.
/// The write DB itself is per-instance local disk — the gate protects the SHARED surfaces:
/// the publish directory and the Cosmos writer role.
/// </summary>
public static class SnapshotWriteGate
{
    /// <summary>
    /// Tries to take the gate. Null = another holder has it (the caller skips its cycle and
    /// retries later — normal during deploy overlap). Creates the gate BLOB on first use; the
    /// CONTAINER must already exist, because this engine never creates one — see
    /// <see cref="SnapshotBlobContainerMissingException"/>. Before enabling this protocol, every
    /// legacy writer must be stopped and any existing empty gate must be reconciled and
    /// initialized by an operator. The create ETag only bootstraps a blob created by this call;
    /// blob leases themselves do not change that ETag, so running old and new gate protocols
    /// concurrently is not supported.
    /// </summary>
    public static Task<WriteGateLease?> TryAcquireAsync(
        SnapshotWriteGateOptions options, CancellationToken cancellationToken = default) =>
        TryAcquireAsync(options, keptBetweenCycles: false, cancellationToken);

    /// <param name="keptBetweenCycles">
    /// True for a process that keeps the lease until it ends (<see cref="WriteGateLease.BeginWorkAsync"/>): one
    /// renewal that fails is then tried again instead of giving the gate up.
    /// </param>
    internal static async Task<WriteGateLease?> TryAcquireAsync(
        SnapshotWriteGateOptions options, bool keptBetweenCycles, CancellationToken cancellationToken)
    {
        ValidateOptions(options);

        if (options.AcquireLease is { } acquireLease)
        {
            var started = options.TimeProvider.GetTimestamp();
            return await acquireLease(cancellationToken) is { } acquired
                ? await ActivateAcquiredLeaseAsync(
                    acquired.Session, options, started, acquired.FreshEmptyMarkerETag, cancellationToken, keptBetweenCycles)
                : null;
        }

        // The container is NOT created here, deliberately — an operator provisions it once, and
        // this then runs under a credential scoped to exactly that container. Creating it would
        // demand a wider credential for no gain, and it is
        // InitializeExistingLegacyMarkerAsync's posture already.
        var container = new BlobContainerClient(options.ConnectionString, options.ContainerName);

        var blob = container.GetBlobClient(options.GateName);
        ETag? freshEmptyMarkerETag = null;
        try
        {
            var createResponse = await blob.UploadAsync(
                BinaryData.FromString(""),
                new BlobUploadOptions { Conditions = new BlobRequestConditions { IfNoneMatch = ETag.All } },
                cancellationToken);
            freshEmptyMarkerETag = createResponse.Value.ETag;
        }
        catch (RequestFailedException exception) when (IsContainerMissing(exception))
        {
            // A throw, never the null return. Null means "another holder has the gate", which
            // tells the caller to skip this cycle and come back later — so reporting a missing
            // container that way would leave a misconfigured deployment idling forever while
            // every health signal said it was fine.
            throw SnapshotBlobContainerMissingException.For(options.ContainerName, "write-gate", exception);
        }
        catch (RequestFailedException exception) when (
            exception.Status is 409 or 412) // exists (or exists-and-leased) — both fine, we only need the blob to be there
        {
        }

        var lease = blob.GetBlobLeaseClient();
        try
        {
            var acquisitionStarted = options.TimeProvider.GetTimestamp();
            var response = await lease.AcquireAsync(options.LeaseDuration, cancellationToken: cancellationToken);
            var session = new AzureWriteGateLeaseSession(blob, lease, response.Value.LeaseId);
            return await ActivateAcquiredLeaseAsync(
                session,
                options,
                acquisitionStarted,
                freshEmptyMarkerETag,
                cancellationToken,
                keptBetweenCycles);
        }
        catch (RequestFailedException exception) when (exception.ErrorCode == BlobErrorCode.LeaseAlreadyPresent)
        {
            return null;
        }
    }

    /// <summary>
    /// Performs the one-time, operator-controlled conversion of an existing zero-byte legacy
    /// marker to the durable v1 clean marker. This deliberately does not create either the
    /// container or blob and is not a blind reset: the caller's proof runs while the existing
    /// blob is exclusively leased and locally fenced. Only a completed proof permits the
    /// ETag-conditioned clean write; every uncertain path leaves the lease unreleased to expire.
    /// </summary>
    public static async Task<SnapshotWriteGateInitializationResult> InitializeExistingLegacyMarkerAsync(
        SnapshotWriteGateOptions options,
        Func<Action, CancellationToken, Task> proveSafeAsync,
        CancellationToken cancellationToken = default)
    {
        ValidateOptions(options);
        ArgumentNullException.ThrowIfNull(proveSafeAsync);

        var blob = new BlobContainerClient(options.ConnectionString, options.ContainerName)
            .GetBlobClient(options.GateName);
        var lease = blob.GetBlobLeaseClient();
        try
        {
            var acquisitionStarted = options.TimeProvider.GetTimestamp();
            var response = await lease.AcquireAsync(options.LeaseDuration, cancellationToken: cancellationToken);
            return await InitializeAcquiredLegacyMarkerAsync(
                new AzureWriteGateLeaseSession(blob, lease, response.Value.LeaseId),
                options,
                acquisitionStarted,
                proveSafeAsync,
                cancellationToken);
        }
        catch (RequestFailedException exception) when (exception.ErrorCode == BlobErrorCode.LeaseAlreadyPresent)
        {
            throw SnapshotWriteGateRecoveryRequiredException.LegacyInitializationRefused(
                options.GateName,
                "The existing marker is leased by another holder, so the no-writer precondition is false.",
                exception);
        }
        catch (RequestFailedException exception) when (IsContainerMissing(exception))
        {
            // Same distinction as in TryAcquireAsync: a missing container is a provisioning
            // problem with a one-line fix, not a marker that could not be acquired as-is.
            throw SnapshotBlobContainerMissingException.For(options.ContainerName, "write-gate", exception);
        }
        catch (RequestFailedException exception)
        {
            throw SnapshotWriteGateRecoveryRequiredException.LegacyInitializationRefused(
                options.GateName,
                "The existing marker could not be acquired exactly as-is; it was not created or rewritten.",
                exception);
        }
    }

    internal static async Task<SnapshotWriteGateInitializationResult> InitializeAcquiredLegacyMarkerAsync(
        IWriteGateLeaseSession session,
        SnapshotWriteGateOptions options,
        long acquisitionStarted,
        Func<Action, CancellationToken, Task> proveSafeAsync,
        CancellationToken cancellationToken)
    {
        var initializer = new LegacyMarkerInitializerLease(session, options, acquisitionStarted);
        try
        {
            WriteGateMarkerSnapshot snapshot;
            try
            {
                snapshot = await session.ReadMarkerAsync(cancellationToken);
            }
            catch (Exception exception)
            {
                throw SnapshotWriteGateRecoveryRequiredException.LegacyInitializationRefused(
                    options.GateName,
                    "The existing marker could not be read under the acquired lease.",
                    exception);
            }

            // Initialization is deliberately narrower than normal marker parsing. Whitespace,
            // malformed JSON, active, and clean markers are all nonempty and therefore refused.
            if (snapshot.Content.ToMemory().Length != 0)
            {
                throw SnapshotWriteGateRecoveryRequiredException.LegacyInitializationRefused(
                    options.GateName,
                    "The existing marker is not exactly the zero-byte legacy marker.");
            }

            using var proofCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                initializer.LostToken);
            initializer.EnsureOwnership();
            await proveSafeAsync(initializer.EnsureOwnership, proofCancellation.Token);
            proofCancellation.Token.ThrowIfCancellationRequested();
            initializer.EnsureOwnership();

            return await initializer.CompleteAsync(snapshot.ETag);
        }
        catch
        {
            await initializer.AbandonAsync();
            throw;
        }
    }

    /// <summary>
    /// Every operation inside a container that is not there answers 404 <c>ContainerNotFound</c>.
    /// Matched on the error code rather than the status, because a blob-level 404
    /// (<c>BlobNotFound</c>) is a different — and entirely normal — answer.
    /// </summary>
    private static bool IsContainerMissing(RequestFailedException exception) =>
        exception.ErrorCode == BlobErrorCode.ContainerNotFound;

    private static void ValidateOptions(SnapshotWriteGateOptions options)
    {
        if (options.LeaseDuration < TimeSpan.FromSeconds(15) || options.LeaseDuration > TimeSpan.FromSeconds(60))
            throw new ArgumentException("LeaseDuration must be between 15 and 60 seconds (Azure lease bounds).");
        if (options.RenewInterval <= TimeSpan.Zero
            || options.RenewInterval >= options.LeaseDuration - options.RenewInterval)
        {
            throw new ArgumentException(
                "RenewInterval must be positive and below half of LeaseDuration so the local ownership fence remains valid until the first renewal.");
        }
        if (options.HandoffOperationTimeout <= TimeSpan.Zero
            || options.HandoffOperationTimeout >= options.LeaseDuration)
        {
            throw new ArgumentException(
                "HandoffOperationTimeout must be positive and below LeaseDuration so clean shutdown cannot wait past the finite lease window.");
        }
        if (options.MaxSelfRecoveriesInARow < 0)
            throw new ArgumentException("MaxSelfRecoveriesInARow cannot be negative; zero switches taking back off.");
        if (options.TakeOverAfter < options.MinimumTakeOverAfter)
            throw new ArgumentException(
                $"TakeOverAfter must be at least {options.MinimumTakeOverAfter.TotalMinutes:0.##} minutes, so that nothing the old " +
                "holder sent can still be on its way. Leave it empty to switch taking over off.");
        if (options.MaxSilentEndsIn24Hours < 1)
            throw new ArgumentException("MaxSilentEndsIn24Hours must be at least 1.");
    }

    /// <summary>
    /// Converts an already-acquired Azure lease into a usable write gate. A durable active
    /// marker is written before the lease can escape to shared-work callers.
    /// </summary>
    internal static async Task<WriteGateLease> ActivateAcquiredLeaseAsync(
        IWriteGateLeaseSession session,
        SnapshotWriteGateOptions options,
        long acquisitionStarted,
        ETag? freshEmptyMarkerETag,
        CancellationToken cancellationToken,
        bool keptBetweenCycles = false)
    {
        var recoveryKey = WriteGateSelfRecovery.KeyFor(options);

        WriteGateMarkerSnapshot snapshot;
        try
        {
            snapshot = await session.ReadMarkerAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // No work was admitted. Do not release an acquisition whose marker state could
            // not be established; the finite lease may expire, but no new holder overlapped it.
            throw;
        }
        catch (Exception exception)
        {
            throw SnapshotWriteGateRecoveryRequiredException.MarkerStateUnknown(
                options.GateName, "The previous marker could not be read under the acquired lease.", exception);
        }

        WriteGateMarker previous;
        try
        {
            previous = WriteGateMarkerCodec.Parse(snapshot.Content);
        }
        catch (Exception exception) when (exception is JsonException or FormatException)
        {
            WriteGateSelfRecovery.Forget(recoveryKey);
            throw SnapshotWriteGateRecoveryRequiredException.MarkerStateUnknown(
                options.GateName, "The durable marker is malformed or uses an unsupported version.", exception);
        }

        var remembered = WriteGateSelfRecovery.Find(recoveryKey);
        // What the new holder carries. Nothing special, unless the marker is active.
        var admission = new WriteGateSelfRecovery.Accepted(0, TookBack: false, TookOver: false, previous.HolderId);
        var silentEnds = previous.SilentEnds ?? [];

        if (previous.State == WriteGateMarkerState.LegacyClean
            && (freshEmptyMarkerETag is null || freshEmptyMarkerETag.Value != snapshot.ETag))
        {
            // The marker was read and no work was admitted, so this lease is released at once:
            // left to expire, it would make the next attempt report "held elsewhere" instead.
            WriteGateSelfRecovery.Forget(recoveryKey);
            await ReleaseAfterRefusalAsync(session, options);
            throw SnapshotWriteGateRecoveryRequiredException.LegacyMarkerNeedsInitialization(options.GateName);
        }

        if (previous.State == WriteGateMarkerState.Active)
        {
            if (WriteGateSelfRecovery.Decide(remembered, previous.HolderId, snapshot.ETag, options) is { } accepted)
            {
                admission = accepted;
            }
            else
            {
                var refusal = WriteGateTakeOver.Refusal(
                    recoveryKey,
                    previous,
                    snapshot.ETag,
                    options,
                    remembered is not null && remembered.StoppedHolderId == previous.HolderId
                        ? $"This process already took the gate back {remembered.RecoveriesInARow} time(s) in a row, the most it may."
                        : null,
                    out silentEnds);
                if (refusal is not null)
                {
                    WriteGateSelfRecovery.Forget(recoveryKey);
                    await ReleaseAfterRefusalAsync(session, options);
                    throw refusal;
                }

                admission = admission with { TookOver = true };
            }
        }
        else
        {
            WriteGateSelfRecovery.Forget(recoveryKey);
        }

        var holderId = Guid.NewGuid().ToString("N");
        ETag activeMarkerETag;
        try
        {
            activeMarkerETag = await session.WriteMarkerAsync(
                WriteGateMarkerCodec.Active(holderId, options.TimeProvider.GetUtcNow(), silentEnds),
                snapshot.ETag,
                cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // The request outcome can be indeterminate. Never return the lease and never
            // release it here: either active persisted, or no shared work ever started.
            WriteGateSelfRecovery.RememberUnadmitted(
                recoveryKey, previous.State == WriteGateMarkerState.Active ? remembered : null, holderId, admission);
            throw;
        }
        catch (Exception exception)
        {
            WriteGateSelfRecovery.RememberUnadmitted(
                recoveryKey, previous.State == WriteGateMarkerState.Active ? remembered : null, holderId, admission);
            throw SnapshotWriteGateRecoveryRequiredException.MarkerStateUnknown(
                options.GateName,
                "The active marker write could not be confirmed.",
                exception,
                SnapshotWriteGateFailureKind.ActiveMarkerUnconfirmed);
        }

        WriteGateSelfRecovery.Forget(recoveryKey);
        WriteGateTakeOver.Forget(recoveryKey);
        return new WriteGateLease(
            session,
            options,
            holderId,
            activeMarkerETag,
            acquisitionStarted,
            recoveryKey,
            admission,
            silentEnds,
            keptBetweenCycles);
    }

    /// <summary>
    /// Releases a lease that was taken only to read a marker the gate refuses. Bounded, and quiet:
    /// a release that fails or hangs leaves the finite lease to expire, and never replaces the refusal.
    /// </summary>
    private static async Task ReleaseAfterRefusalAsync(IWriteGateLeaseSession session, SnapshotWriteGateOptions options)
    {
        var timeout = options.HandoffOperationTimeout;
        using var timeoutCts = new CancellationTokenSource(timeout);
        Task release;
        try
        {
            release = session.ReleaseAsync(timeoutCts.Token);
        }
        catch
        {
            return;
        }

        try
        {
            await release.WaitAsync(timeout);
        }
        catch
        {
            timeoutCts.Cancel();
            _ = release.ContinueWith(
                completed => _ = completed.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }
}

/// <summary>
/// What this process remembers about a gate that one of its own holders left active. In memory only,
/// so a restarted process, a second instance or another slot never has it and still refuses.
/// <list type="bullet">
/// <item>A <b>stopped holder</b>: its holder confirmed that all its work had stopped
/// (<see cref="WriteGateLease.ConfirmWorkStopped"/>), and then its hand-off failed. An active marker
/// with that holder id and that ETag proves that no one wrote the marker since, and every holder writes
/// the marker before it works, so no one worked since either.</item>
/// <item><b>Unadmitted holders</b>: active writes that were not confirmed. Each may have landed, but no
/// work ran under any of them. A marker with one of those holder ids (made by this process for that one
/// write) is accepted on the id alone. All of them are kept until a write is confirmed, because a later
/// write that failed cleanly leaves the marker with an earlier one.</item>
/// </list>
/// Every unadmitted holder carries the take-back count it was written with, so a take-back write that
/// landed unconfirmed still counts toward the limit, and whether that write was itself a take-back.
/// </summary>
internal static class WriteGateSelfRecovery
{
    private static readonly ConcurrentDictionary<string, Entry> Entries = new(StringComparer.Ordinal);

    internal sealed record Entry(
        string? StoppedHolderId,
        ETag? StoppedMarkerETag,
        int RecoveriesInARow,
        ImmutableDictionary<string, Accepted> UnadmittedHolders);

    /// <summary>What accepting a marker means for the new holder.</summary>
    /// <param name="RecoveriesInARow">The take-backs in a row that the new holder carries.</param>
    /// <param name="TookBack">True when the gate changes hands because a holder of this process stopped without handing it back.</param>
    /// <param name="TookOver">True when the gate changes hands after a silent end (<see cref="WriteGateTakeOver"/>).</param>
    /// <param name="PreviousHolderId">
    /// The holder that worked last. Not a holder of an unconfirmed write: no work ran under that one, so it
    /// carries the holder before it.
    /// </param>
    internal readonly record struct Accepted(int RecoveriesInARow, bool TookBack, bool TookOver, string? PreviousHolderId);

    /// <summary>The gate's blob address without any query string, so a credential never becomes part of a key.</summary>
    internal static string KeyFor(SnapshotWriteGateOptions options) =>
        new BlobContainerClient(options.ConnectionString, options.ContainerName)
            .GetBlobClient(options.GateName)
            .Uri.GetLeftPart(UriPartial.Path)
        + (options.ProcessTag is null ? "" : $"#{options.ProcessTag}");

    internal static Entry? Find(string key) => Entries.TryGetValue(key, out var entry) ? entry : null;

    internal static void Forget(string key) => Entries.TryRemove(key, out _);

    internal static void RememberStopped(string key, string holderId, ETag activeMarkerETag, int recoveriesInARow) =>
        Entries[key] = new Entry(holderId, activeMarkerETag, recoveriesInARow, ImmutableDictionary<string, Accepted>.Empty);

    /// <summary>
    /// Adds an unconfirmed active write to the entry it was accepted against (null when the marker was
    /// not active). That entry stays: when the write did not land, the marker still holds the earlier
    /// holder, and that one must stay acceptable.
    /// </summary>
    internal static void RememberUnadmitted(string key, Entry? acceptedAgainst, string holderId, Accepted admission)
    {
        var entry = acceptedAgainst ?? new Entry(null, null, 0, ImmutableDictionary<string, Accepted>.Empty);
        Entries[key] = entry with { UnadmittedHolders = entry.UnadmittedHolders.SetItem(holderId, admission) };
    }

    /// <summary>Null: refuse the active marker. Otherwise what accepting it means for the new holder.</summary>
    internal static Accepted? Decide(Entry? remembered, string? markerHolderId, ETag markerETag, SnapshotWriteGateOptions options)
    {
        if (remembered is null || markerHolderId is null)
            return null;

        // Our own unconfirmed write landed. Accepting it is not a new take-back: it carries what it was written with.
        // So it is accepted also when take-backs are off.
        if (remembered.UnadmittedHolders.TryGetValue(markerHolderId, out var unadmitted))
            return unadmitted;

        if (options.MaxSelfRecoveriesInARow == 0)
            return null;

        if (string.Equals(markerHolderId, remembered.StoppedHolderId, StringComparison.Ordinal)
            && remembered.StoppedMarkerETag is { } stoppedETag
            && stoppedETag == markerETag
            && remembered.RecoveriesInARow < options.MaxSelfRecoveriesInARow)
        {
            return new Accepted(remembered.RecoveriesInARow + 1, TookBack: true, TookOver: false, markerHolderId);
        }

        return null;
    }
}

/// <summary>
/// Whether this process may take over an active marker that is not its own to take back
/// (<see cref="SnapshotWriteGateOptions.TakeOverAfter"/>). Two facts decide. The marker must be unchanged for
/// long enough, measured with this process's own clock from the first time it held the free lease with that
/// marker: every holder writes the marker before it works, so an unchanged marker means that nobody worked.
/// And the marker's own list of silent ends must still be short enough.
/// </summary>
internal static class WriteGateTakeOver
{
    private static readonly TimeSpan CountedFor = TimeSpan.FromHours(24);

    private static readonly ConcurrentDictionary<string, (ETag Marker, long FirstHeld)> Watched = new(StringComparer.Ordinal);

    internal static void Forget(string key) => Watched.TryRemove(key, out _);

    /// <summary>
    /// Null: take over, and <paramref name="silentEnds"/> is the list for the new marker, with this silent end
    /// in it. Its time is the marker's last change, the last sign of life of the holder that ended.
    /// </summary>
    internal static SnapshotWriteGateRecoveryRequiredException? Refusal(
        string key,
        WriteGateMarker marker,
        ETag markerETag,
        SnapshotWriteGateOptions options,
        string? whyNotTakenBack,
        out IReadOnlyList<DateTimeOffset> silentEnds)
    {
        var lastChange = marker.UpdatedAtUtc!.Value;
        silentEnds = [.. Recent(marker.SilentEnds ?? [], lastChange), lastChange];

        if (options.TakeOverAfter is not { } takeOverAfter)
            return SnapshotWriteGateRecoveryRequiredException.UncleanTakeover(
                options.GateName, marker.HolderId, lastChange, whyNotTakenBack);

        // Counted from the marker alone, back from its last change. So it stays refused however long nobody
        // looks, until a person deletes the marker.
        if (silentEnds.Count >= options.MaxSilentEndsIn24Hours)
        {
            return SnapshotWriteGateRecoveryRequiredException.UncleanTakeover(
                options.GateName,
                marker.HolderId,
                lastChange,
                $"It is silent end number {silentEnds.Count} within 24 hours, so no process takes over any more.");
        }

        // Only a changed marker starts the wait again. Another waiting process that takes the lease for a
        // moment does not write, so two waiting processes never delay each other.
        var now = options.TimeProvider.GetTimestamp();
        var watched = Watched.AddOrUpdate(
            key,
            _ => (markerETag, now),
            (_, known) => known.Marker == markerETag ? known : (markerETag, now));
        var waited = options.TimeProvider.GetElapsedTime(watched.FirstHeld, now);
        return waited >= takeOverAfter
            ? null
            : SnapshotWriteGateRecoveryRequiredException.WaitingToTakeOver(
                options.GateName, marker.HolderId, lastChange, takeOverAfter - waited);
    }

    /// <summary>The silent ends within the 24 hours before <paramref name="at"/>: what a marker written then carries.</summary>
    internal static IReadOnlyList<DateTimeOffset> Recent(IReadOnlyList<DateTimeOffset> silentEnds, DateTimeOffset at) =>
        [.. silentEnds.Where(end => end > at - CountedFor)];
}

/// <summary>
/// The gate's durable marker proves whether the prior lease holder stopped cleanly. Two recoveries are
/// automatic: a process takes back a marker that its own holder left after confirming that its work had
/// stopped (<see cref="WriteGateSelfRecovery"/>), and, when the host allows it, a process takes over after
/// a silent end (<see cref="SnapshotWriteGateOptions.TakeOverAfter"/>). Otherwise: first prove the old
/// process is stopped and reconcile shared/local state, then reset the marker under operator control.
/// </summary>
public sealed class SnapshotWriteGateRecoveryRequiredException : InvalidOperationException
{
    public string GateName { get; }
    public string? RecordedHolderId { get; }
    public DateTimeOffset? RecordedAtUtc { get; }

    /// <summary>Why the gate failed, so callers can tell a stuck marker from a short storage error.</summary>
    public SnapshotWriteGateFailureKind Kind { get; }

    private SnapshotWriteGateRecoveryRequiredException(
        string gateName,
        SnapshotWriteGateFailureKind kind,
        string message,
        string? recordedHolderId = null,
        DateTimeOffset? recordedAtUtc = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        GateName = gateName;
        Kind = kind;
        RecordedHolderId = recordedHolderId;
        RecordedAtUtc = recordedAtUtc;
    }

    internal static SnapshotWriteGateRecoveryRequiredException UncleanTakeover(
        string gateName,
        string? holderId,
        DateTimeOffset? recordedAtUtc,
        string? detail = null) => new(
            gateName,
            SnapshotWriteGateFailureKind.UncleanTakeover,
            $"Write gate '{gateName}' records an unclean prior holder and refuses automatic takeover. " +
            (detail is null ? "" : detail + " ") +
            "No shared work was admitted. Independently prove the prior holder is stopped, reconcile " +
            "Cosmos and local state, then reset the durable gate marker under explicit operator control.",
            holderId,
            recordedAtUtc);

    internal static SnapshotWriteGateRecoveryRequiredException WaitingToTakeOver(
        string gateName,
        string? holderId,
        DateTimeOffset recordedAtUtc,
        TimeSpan remaining) => new(
            gateName,
            SnapshotWriteGateFailureKind.WaitingToTakeOver,
            $"Write gate '{gateName}' was left active by a holder that ended without handing it back. " +
            $"This process takes over in {remaining.TotalSeconds:F0} s if the marker does not change until then. " +
            "No shared work was admitted, and nobody needs to do anything.",
            holderId,
            recordedAtUtc);

    internal static SnapshotWriteGateRecoveryRequiredException MarkerStateUnknown(
        string gateName,
        string detail,
        Exception? innerException = null,
        SnapshotWriteGateFailureKind kind = SnapshotWriteGateFailureKind.MarkerStateUnknown) => new(
            gateName,
            kind,
            $"Write gate '{gateName}' cannot prove a clean handoff. {detail} No shared work was admitted. " +
            "Independently prove the prior holder is stopped, reconcile Cosmos and local state, then " +
            "inspect or reset the durable gate marker under explicit operator control.",
            innerException: innerException);

    internal static SnapshotWriteGateRecoveryRequiredException LegacyMarkerNeedsInitialization(string gateName) => new(
        gateName,
        SnapshotWriteGateFailureKind.LegacyMarkerNeedsInitialization,
        $"Write gate '{gateName}' has an existing empty legacy marker, so a clean predecessor shutdown " +
        "cannot be proved during a mixed-version rollout. No shared work was admitted. Independently " +
        "prove every prior holder is stopped, reconcile Cosmos and local state, then initialize the " +
        "durable gate marker under explicit operator control.");

    internal static SnapshotWriteGateRecoveryRequiredException LegacyInitializationRefused(
        string gateName,
        string detail,
        Exception? innerException = null) => new(
            gateName,
            SnapshotWriteGateFailureKind.LegacyInitializationRefused,
            $"Write gate '{gateName}' legacy-marker initialization refused. {detail} " +
            "No shared work was admitted and no clean marker was claimed.",
            innerException: innerException);
}

public enum SnapshotWriteGateFailureKind
{
    /// <summary>The marker is active, and this process may not take it back.</summary>
    UncleanTakeover,

    /// <summary>The marker is the old empty one, which an operator initializes once.</summary>
    LegacyMarkerNeedsInitialization,

    /// <summary>The marker could not be read or parsed. Often a short storage error.</summary>
    MarkerStateUnknown,

    /// <summary>The active marker write was not confirmed. No work was admitted.</summary>
    ActiveMarkerUnconfirmed,

    /// <summary>The hand-off at the end of the work did not confirm the clean marker.</summary>
    HandoffFailed,

    /// <summary>The operator's one-time legacy-marker initialization was refused.</summary>
    LegacyInitializationRefused,

    /// <summary>
    /// A holder ended without handing the gate back, and this process waits until it may take over
    /// (<see cref="SnapshotWriteGateOptions.TakeOverAfter"/>). Not a fault: try again later.
    /// </summary>
    WaitingToTakeOver,
}

/// <summary>How one hand-off ended, and how long it took.</summary>
public sealed record WriteGateHandoff(TimeSpan Duration, WriteGateHandoffOutcome Outcome);

public enum WriteGateHandoffOutcome
{
    /// <summary>The clean marker was written and confirmed.</summary>
    Clean,

    /// <summary>The renewal loop did not stop within the time limit.</summary>
    RenewalLoopDidNotStop,

    /// <summary>The lease was lost before the clean marker could be written.</summary>
    LeaseLost,

    /// <summary>The final renewal failed or did not finish within the time limit.</summary>
    FinalRenewalFailed,

    /// <summary>The clean marker write failed or did not finish within the time limit.</summary>
    CleanMarkerWriteFailed,

    /// <summary>The time limit ran out before the next step could be sent.</summary>
    BudgetExhausted,
}

public sealed record SnapshotWriteGateInitializationResult(
    string LeaseId,
    string HolderId,
    DateTimeOffset InitializedAtUtc,
    ETag CleanMarkerETag);

/// <summary>
/// Holds and renews the raw legacy-marker lease while an operator proof runs. Unlike a normal
/// write gate it admits no shared work and writes no active marker. Success writes and confirms
/// clean; every other path stops renewal without releasing, so the finite lease is the fence.
/// </summary>
internal sealed class LegacyMarkerInitializerLease
{
    private readonly IWriteGateLeaseSession session;
    private readonly string gateName;
    private readonly TimeSpan handoffOperationTimeout;
    private readonly TimeProvider timeProvider;
    private readonly CancellationTokenSource stopRenewingCts = new();
    private readonly LeaseOwnershipFence ownershipFence;
    private readonly Task renewLoop;
    private int completionStarted;

    internal LegacyMarkerInitializerLease(
        IWriteGateLeaseSession session,
        SnapshotWriteGateOptions options,
        long acquisitionStarted)
    {
        this.session = session;
        gateName = options.GateName;
        handoffOperationTimeout = options.HandoffOperationTimeout;
        timeProvider = options.TimeProvider;
        ownershipFence = new LeaseOwnershipFence(
            options.TimeProvider,
            options.LeaseDuration,
            options.RenewInterval,
            acquisitionStarted);
        renewLoop = RenewLoopAsync(options.RenewInterval);
    }

    internal CancellationToken LostToken => ownershipFence.LostToken;

    internal void EnsureOwnership() => ownershipFence.EnsureOwnership();

    internal async Task<SnapshotWriteGateInitializationResult> CompleteAsync(ETag legacyMarkerETag)
    {
        if (Interlocked.Exchange(ref completionStarted, 1) != 0)
            throw new InvalidOperationException("Legacy marker initialization has already ended.");

        var handoffBudget = Stopwatch.StartNew();
        try
        {
            await StopRenewingAsync(handoffBudget);
            if (LostToken.IsCancellationRequested)
            {
                throw SnapshotWriteGateRecoveryRequiredException.LegacyInitializationRefused(
                    gateName,
                    "Lease ownership was lost before the clean marker could be written.");
            }

            var renewalStarted = timeProvider.GetTimestamp();
            await WaitForHandoffAsync(session.RenewAsync, RemainingHandoffTime(handoffBudget));
            ownershipFence.Confirm(renewalStarted);
            ownershipFence.EnsureOwnership();

            var holderId = $"operator-initialization-{Guid.NewGuid():N}";
            var initializedAt = timeProvider.GetUtcNow();
            var cleanETag = await WaitForHandoffAsync(
                cancellationToken => session.WriteMarkerAsync(
                    WriteGateMarkerCodec.Clean(holderId, initializedAt),
                    legacyMarkerETag,
                    cancellationToken),
                RemainingHandoffTime(handoffBudget));

            var confirmation = await WaitForHandoffAsync(
                session.ReadMarkerAsync,
                RemainingHandoffTime(handoffBudget));
            var confirmedMarker = WriteGateMarkerCodec.Parse(confirmation.Content);
            if (confirmation.ETag != cleanETag
                || confirmedMarker.State != WriteGateMarkerState.Clean
                || !string.Equals(confirmedMarker.HolderId, holderId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "The clean-marker readback did not exactly confirm the conditioned write.");
            }

            try
            {
                await WaitForHandoffAsync(session.ReleaseAsync, RemainingHandoffTime(handoffBudget));
            }
            catch
            {
                // The confirmed clean marker is sufficient. A failed release simply leaves a
                // finite lease that expires without admitting overlapping work.
            }

            DisposeResources();
            return new SnapshotWriteGateInitializationResult(
                session.LeaseId,
                holderId,
                initializedAt,
                cleanETag);
        }
        catch (SnapshotWriteGateRecoveryRequiredException)
        {
            ownershipFence.Lose();
            DisposeResourcesWhenSafe();
            throw;
        }
        catch (Exception exception)
        {
            ownershipFence.Lose();
            DisposeResourcesWhenSafe();
            throw SnapshotWriteGateRecoveryRequiredException.LegacyInitializationRefused(
                gateName,
                "The clean-marker write or readback could not be confirmed; the lease was deliberately not released.",
                exception);
        }
    }

    internal async Task AbandonAsync()
    {
        if (Interlocked.Exchange(ref completionStarted, 1) != 0)
            return;

        stopRenewingCts.Cancel();
        try
        {
            await renewLoop.WaitAsync(handoffOperationTimeout);
            ownershipFence.Lose();
            DisposeResources();
        }
        catch
        {
            ownershipFence.Lose();
            DisposeResourcesWhenSafe();
        }
        // Deliberately no marker write and no release. A proof/read/renew failure remains
        // fenced until Azure expires the finite lease.
    }

    private async Task RenewLoopAsync(TimeSpan interval)
    {
        try
        {
            using var timer = new PeriodicTimer(interval);
            while (await timer.WaitForNextTickAsync(stopRenewingCts.Token))
            {
                var renewalStarted = timeProvider.GetTimestamp();
                await session.RenewAsync(stopRenewingCts.Token);
                ownershipFence.Confirm(renewalStarted);
            }
        }
        catch (OperationCanceledException) when (stopRenewingCts.IsCancellationRequested)
        {
        }
        catch
        {
            ownershipFence.Lose();
        }
    }

    private async Task StopRenewingAsync(Stopwatch handoffBudget)
    {
        stopRenewingCts.Cancel();
        try
        {
            await renewLoop.WaitAsync(RemainingHandoffTime(handoffBudget));
        }
        catch (TimeoutException exception)
        {
            ownershipFence.Lose();
            throw SnapshotWriteGateRecoveryRequiredException.LegacyInitializationRefused(
                gateName,
                "The renewal loop did not stop within the handoff bound; no marker was written and the lease was not released.",
                exception);
        }
    }

    private TimeSpan RemainingHandoffTime(Stopwatch handoffBudget)
    {
        var remaining = handoffOperationTimeout - handoffBudget.Elapsed;
        return remaining > TimeSpan.Zero
            ? remaining
            : throw new TimeoutException("The legacy-marker initialization handoff budget was exhausted.");
    }

    private static async Task WaitForHandoffAsync(
        Func<CancellationToken, Task> operation,
        TimeSpan timeout)
    {
        using var timeoutCts = new CancellationTokenSource(timeout);
        var task = operation(timeoutCts.Token);
        try
        {
            await task.WaitAsync(timeout);
        }
        catch (TimeoutException)
        {
            timeoutCts.Cancel();
            ObserveLateFailure(task);
            throw;
        }
    }

    private static async Task<T> WaitForHandoffAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        TimeSpan timeout)
    {
        using var timeoutCts = new CancellationTokenSource(timeout);
        var task = operation(timeoutCts.Token);
        try
        {
            return await task.WaitAsync(timeout);
        }
        catch (TimeoutException)
        {
            timeoutCts.Cancel();
            ObserveLateFailure(task);
            throw;
        }
    }

    private static void ObserveLateFailure(Task task) =>
        _ = task.ContinueWith(
            completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    private void DisposeResourcesWhenSafe()
    {
        if (renewLoop.IsCompleted)
            DisposeResources();
        else
            _ = renewLoop.ContinueWith(
                _ => DisposeResources(),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
    }

    private void DisposeResources()
    {
        stopRenewingCts.Dispose();
        ownershipFence.Dispose();
    }
}

/// <summary>
/// A held gate. Renews itself in the background until disposed; if a renewal fails (network
/// partition, lease stolen, clock trouble), <see cref="LostToken"/> fires — check it before
/// publish-critical sections and abort the cycle when it's set.
/// </summary>
public sealed class WriteGateLease : IAsyncDisposable
{
    /// <summary>How often one marker write is sent. Each refusal has its own late or lost write behind it.</summary>
    private const int MarkerWriteAttempts = 3;

    private readonly IWriteGateLeaseSession session;
    private readonly CancellationTokenSource stopRenewingCts = new();
    private readonly LeaseOwnershipFence ownershipFence;
    private readonly string gateName;
    private readonly string holderId;
    private readonly TimeSpan handoffOperationTimeout;
    private readonly TimeProvider timeProvider;
    private readonly Task renewLoop;
    private readonly string recoveryKey;
    private readonly int recoveriesInARow;
    private readonly IReadOnlyList<DateTimeOffset> silentEnds;
    private int disposeStarted;
    private int workStoppedConfirmed;

    // The marker as this holder last knew it. After a write without an answer its ETag is not known.
    private ETag markerETag;
    private WriteGateMarkerState markerState = WriteGateMarkerState.Active;
    private bool markerWriteUnanswered;

    public string LeaseId => session.LeaseId;

    /// <summary>The id under which this holder writes the marker.</summary>
    internal string HolderId => holderId;

    /// <summary>The holder that worked under this gate before this one. Null when the gate is new.</summary>
    internal string? PreviousHolderId { get; }

    /// <summary>The silent ends that the marker counts, the one that this holder took over from included.</summary>
    internal int SilentEndsIn24Hours => silentEnds.Count;

    /// <summary>Fires when the lease could not be renewed — the caller no longer holds the gate.</summary>
    public CancellationToken LostToken => ownershipFence.LostToken;

    /// <summary>
    /// True when this process took the gate back: its own earlier holder left the marker active
    /// after its work had stopped (<see cref="ConfirmWorkStopped"/>), and no one wrote the marker since.
    /// Also true when this acquire accepts an earlier take-back write that landed but was not confirmed.
    /// False when it only accepts its own unconfirmed write over a marker that was not taken back.
    /// </summary>
    public bool Recovered { get; }

    /// <summary>
    /// True when the holder before this one ended without handing the gate back, and this process took over
    /// after the wait (<see cref="SnapshotWriteGateOptions.TakeOverAfter"/>). When that holder belonged to
    /// another process, this process's own state is out of date: it must begin again from the shared state.
    /// </summary>
    public bool TookOver { get; }

    /// <summary>
    /// How the hand-off in <see cref="DisposeAsync"/> ended. Null until it ends; set also when it throws. For a
    /// lease that is kept between cycles: how the last cycle's end was written.
    /// </summary>
    public WriteGateHandoff? Handoff { get; private set; }

    internal WriteGateLease(
        IWriteGateLeaseSession session,
        SnapshotWriteGateOptions options,
        string holderId,
        ETag activeMarkerETag,
        long acquisitionStarted,
        string recoveryKey,
        WriteGateSelfRecovery.Accepted admission,
        IReadOnlyList<DateTimeOffset> silentEnds,
        bool keptBetweenCycles)
    {
        this.session = session;
        gateName = options.GateName;
        this.holderId = holderId;
        markerETag = activeMarkerETag;
        this.recoveryKey = recoveryKey;
        this.silentEnds = silentEnds;
        recoveriesInARow = admission.RecoveriesInARow;
        Recovered = admission.TookBack;
        TookOver = admission.TookOver;
        PreviousHolderId = admission.PreviousHolderId;
        handoffOperationTimeout = options.HandoffOperationTimeout;
        timeProvider = options.TimeProvider;
        ownershipFence = new LeaseOwnershipFence(
            options.TimeProvider,
            options.LeaseDuration,
            options.RenewInterval,
            acquisitionStarted,
            // Another process may take over only after this one has stopped its sends, so this one must notice
            // the loss by itself, also while nobody asks.
            loseWhenExpired: options.TakeOverAfter is not null);
        renewLoop = keptBetweenCycles
            ? RenewUntilLostAsync(options.RenewInterval)
            : RenewLoopAsync(options.RenewInterval);
    }

    /// <summary>
    /// Fails closed unless a recent, successful Azure acquire/renew still proves this holder
    /// owns the lease. Unlike <see cref="LostToken"/>, this synchronous fence also catches a
    /// process that was suspended past lease expiry before its renewal loop can resume.
    /// </summary>
    public void EnsureOwnership() => ownershipFence.EnsureOwnership();

    /// <summary>
    /// The caller states that all work under this lease has finished and that no write is still on
    /// its way: every request was awaited to its end, none was only cancelled. Refused (false) when
    /// the lease was already lost or the hand-off has begun. If the hand-off then fails, this process
    /// may take the gate back (<see cref="SnapshotWriteGateOptions.MaxSelfRecoveriesInARow"/>).
    /// Not calling it keeps the strict behaviour: an active marker then needs an operator.
    /// </summary>
    public bool ConfirmWorkStopped()
    {
        if (Volatile.Read(ref disposeStarted) != 0 || LostToken.IsCancellationRequested)
            return false;
        Volatile.Write(ref workStoppedConfirmed, 1);
        return true;
    }

    private async Task RenewLoopAsync(TimeSpan interval)
    {
        try
        {
            using var timer = new PeriodicTimer(interval);
            while (await timer.WaitForNextTickAsync(stopRenewingCts.Token))
            {
                // Starting the validity window before the service call is conservative: time
                // spent awaiting the successful response is never added to our local proof.
                var renewalStarted = timeProvider.GetTimestamp();
                await session.RenewAsync(stopRenewingCts.Token);
                ownershipFence.Confirm(renewalStarted);
            }
        }
        catch (OperationCanceledException) when (stopRenewingCts.IsCancellationRequested)
        {
            // Disposal — the normal exit.
        }
        catch
        {
            // Renewal failed: we no longer hold the gate. The lease will expire on its own;
            // signalling the loss is this loop's only remaining job.
            ownershipFence.Lose();
        }
    }

    /// <summary>
    /// The renewals of a lease that is kept between cycles. One renewal that fails does not give the gate up:
    /// it is tried again until the fence expires. An answer that says the lease is gone does.
    /// </summary>
    private async Task RenewUntilLostAsync(TimeSpan interval)
    {
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(stopRenewingCts.Token, ownershipFence.LostToken);
        var wait = interval;
        try
        {
            while (true)
            {
                await Task.Delay(wait, ended.Token);
                var renewalStarted = timeProvider.GetTimestamp();
                try
                {
                    // Limited, so that one request without an answer does not use up the whole window.
                    await WaitForHandoffAsync(session.RenewAsync, interval, ended.Token);
                    ownershipFence.Confirm(renewalStarted);
                    wait = interval;
                }
                catch (RequestFailedException exception) when (exception.Status is 404 or 409 or 412)
                {
                    ownershipFence.Lose();
                    return;
                }
                catch (Exception) when (!ended.IsCancellationRequested)
                {
                    wait = TimeSpan.FromTicks(Math.Min(interval.Ticks, TimeSpan.FromSeconds(2).Ticks));
                }
            }
        }
        catch (Exception) when (ended.IsCancellationRequested)
        {
            // Disposal, or the fence expired: how the last renewal ended does not matter any more.
        }
    }

    /// <summary>Whether the marker says, as far as this holder knows, that no cycle runs.</summary>
    internal bool MarkerIsClean => markerState == WriteGateMarkerState.Clean && !markerWriteUnanswered;

    /// <summary>
    /// For a lease that is kept between cycles: writes the marker active for the next cycle. No work may begin
    /// before this returns, because an active marker is the only sign of work that a silent end leaves.
    /// </summary>
    internal async Task BeginWorkAsync(CancellationToken cancellationToken)
    {
        EnsureOwnership();
        Handoff = null;
        await WriteMarkerAsync(WriteGateMarkerState.Active, Stopwatch.StartNew(), cancellationToken);
        EnsureOwnership();
        Volatile.Write(ref workStoppedConfirmed, 0);
    }

    /// <summary>
    /// For a lease that is kept between cycles: writes the marker clean after a cycle, whose work must have
    /// stopped, and keeps the lease. Returns what went wrong, or null. After a failure the marker may still say
    /// active, so the caller tries again (<see cref="MarkerIsClean"/>); the next cycle and the hand-off write it too.
    /// </summary>
    internal async Task<Exception?> EndWorkAsync()
    {
        var budget = Stopwatch.StartNew();
        try
        {
            EnsureOwnership();
            await WriteMarkerAsync(WriteGateMarkerState.Clean, budget, CancellationToken.None);
            Handoff = new WriteGateHandoff(budget.Elapsed, WriteGateHandoffOutcome.Clean);
            return null;
        }
        catch (Exception exception)
        {
            Handoff = new WriteGateHandoff(budget.Elapsed,
                LostToken.IsCancellationRequested ? WriteGateHandoffOutcome.LeaseLost
                : exception is HandoffBudgetExhaustedException ? WriteGateHandoffOutcome.BudgetExhausted
                : WriteGateHandoffOutcome.CleanMarkerWriteFailed);
            return exception;
        }
    }

    /// <summary>
    /// Writes the marker under the held lease. A write without an answer can still land later, so the next write
    /// first reads which marker is there and replaces exactly that one: the late write then carries an old ETag,
    /// and the service refuses it. The late write can also land between that read and this write, and then this
    /// write is the one with the old ETag. The storage client also sends a write again when its answer is lost, and
    /// that second one is refused although the first one landed. So a refused write reads the marker again and is sent
    /// again, as long as the marker is this holder's own. When the lease is gone, the read is refused too.
    /// </summary>
    private async Task WriteMarkerAsync(WriteGateMarkerState state, Stopwatch budget, CancellationToken cancellationToken)
    {
        if (markerWriteUnanswered)
            await ReadOwnMarkerETagAsync(budget, cancellationToken);

        var updatedAt = timeProvider.GetUtcNow();
        var content = state == WriteGateMarkerState.Clean
            ? WriteGateMarkerCodec.Clean(holderId, updatedAt, silentEnds)
            : WriteGateMarkerCodec.Active(holderId, updatedAt, silentEnds);
        markerWriteUnanswered = true;
        for (var attempt = 1; ; attempt++)
        {
            var expected = markerETag;
            try
            {
                markerETag = await WaitForHandoffAsync(
                    token => session.WriteMarkerAsync(content, expected, token), RemainingHandoffTime(budget), cancellationToken);
                break;
            }
            catch (RequestFailedException exception) when (exception.Status == 412 && attempt < MarkerWriteAttempts)
            {
                await ReadOwnMarkerETagAsync(budget, cancellationToken);
            }
        }

        markerWriteUnanswered = false;
        markerState = state;
    }

    /// <summary>Reads which of this holder's own markers is there. A marker of another holder is never replaced.</summary>
    private async Task ReadOwnMarkerETagAsync(Stopwatch budget, CancellationToken cancellationToken)
    {
        var current = await WaitForHandoffAsync(session.ReadMarkerAsync, RemainingHandoffTime(budget), cancellationToken);
        if (!string.Equals(WriteGateMarkerCodec.Parse(current.Content).HolderId, holderId, StringComparison.Ordinal))
            throw new InvalidOperationException("The marker was changed by someone else while this process held the gate.");
        markerETag = current.ETag;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposeStarted, 1) != 0)
            return;

        if (MarkerIsClean)
        {
            await ReleaseBetweenCyclesAsync();
            return;
        }

        // Callers dispose only after all admitted shared work has stopped. Stop and observe
        // the renewal loop before recording that clean shutdown under the still-held lease.
        var handoffBudget = Stopwatch.StartNew();
        stopRenewingCts.Cancel();
        try
        {
            await renewLoop.WaitAsync(RemainingHandoffTime(handoffBudget));
        }
        catch (TimeoutException exception)
        {
            // A transport that ignores cancellation must not hold disposal open or permit a
            // clean marker. Keep the active marker and defer resource cleanup until the loop
            // really exits; it may still touch the fence after this method returns.
            ownershipFence.Lose();
            _ = renewLoop.ContinueWith(
                _ => DisposeResources(),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            EndFailedHandoff(
                exception is HandoffBudgetExhaustedException
                    ? WriteGateHandoffOutcome.BudgetExhausted
                    : WriteGateHandoffOutcome.RenewalLoopDidNotStop,
                handoffBudget);
            throw SnapshotWriteGateRecoveryRequiredException.MarkerStateUnknown(
                gateName,
                "The renewal loop did not stop within the handoff bound; the active marker was left in place and the lease was not released.",
                exception,
                SnapshotWriteGateFailureKind.HandoffFailed);
        }
        catch
        {
            // Renewal-loop failures were already signalled via LostToken.
        }

        if (LostToken.IsCancellationRequested)
        {
            DisposeResources();
            EndFailedHandoff(WriteGateHandoffOutcome.LeaseLost, handoffBudget);
            throw SnapshotWriteGateRecoveryRequiredException.MarkerStateUnknown(
                gateName,
                "Lease ownership was lost before a clean marker could be confirmed; the active marker was left in place.",
                kind: SnapshotWriteGateFailureKind.HandoffFailed);
        }

        var step = WriteGateHandoffOutcome.FinalRenewalFailed;
        try
        {
            // Refresh once after work has stopped so the clean-marker/release pair has a full
            // lease window. The marker remains active if this Azure confirmation fails.
            var renewalStarted = timeProvider.GetTimestamp();
            await WaitForHandoffAsync(session.RenewAsync, RemainingHandoffTime(handoffBudget));
            ownershipFence.Confirm(renewalStarted);
            ownershipFence.EnsureOwnership();

            step = WriteGateHandoffOutcome.CleanMarkerWriteFailed;
            await WriteMarkerAsync(WriteGateMarkerState.Clean, handoffBudget, CancellationToken.None);
        }
        catch (Exception exception)
        {
            ownershipFence.Lose();
            DisposeResources();
            EndFailedHandoff(
                exception is HandoffBudgetExhaustedException ? WriteGateHandoffOutcome.BudgetExhausted : step,
                handoffBudget);
            throw SnapshotWriteGateRecoveryRequiredException.MarkerStateUnknown(
                gateName,
                "The clean marker could not be confirmed; the lease was deliberately not released.",
                exception,
                SnapshotWriteGateFailureKind.HandoffFailed);
        }

        // The marker is clean, so whatever this process remembered about the gate is out of date.
        WriteGateSelfRecovery.Forget(recoveryKey);

        try
        {
            await WaitForHandoffAsync(session.ReleaseAsync, RemainingHandoffTime(handoffBudget));
        }
        catch
        {
            // Work is stopped and the durable clean marker is confirmed. Whether release
            // landed or the finite lease expires later, a successor cannot overlap this holder.
        }

        Handoff = new WriteGateHandoff(handoffBudget.Elapsed, WriteGateHandoffOutcome.Clean);
        DisposeResources();
    }

    /// <summary>
    /// The hand-off of a kept lease between two cycles: the marker is clean already, so only the lease is given
    /// back. A release that fails, also because the lease was lost, leaves a lease that ends by itself.
    /// </summary>
    private async Task ReleaseBetweenCyclesAsync()
    {
        var budget = Stopwatch.StartNew();
        stopRenewingCts.Cancel();
        try
        {
            await renewLoop.WaitAsync(RemainingHandoffTime(budget));
            await WaitForHandoffAsync(session.ReleaseAsync, RemainingHandoffTime(budget));
        }
        catch
        {
            // Nothing is at risk: no work runs, and the marker says so.
        }

        WriteGateSelfRecovery.Forget(recoveryKey);
        Handoff = new WriteGateHandoff(budget.Elapsed, WriteGateHandoffOutcome.Clean);
        if (renewLoop.IsCompleted)
            DisposeResources();
        else
            _ = renewLoop.ContinueWith(
                _ => DisposeResources(),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
    }

    /// <summary>
    /// Records how the hand-off failed. When the caller confirmed that its work had stopped, this
    /// process remembers the active marker it leaves, so its next acquire may take the gate back.
    /// </summary>
    private void EndFailedHandoff(WriteGateHandoffOutcome outcome, Stopwatch handoffBudget)
    {
        Handoff = new WriteGateHandoff(handoffBudget.Elapsed, outcome);
        if (Volatile.Read(ref workStoppedConfirmed) != 0)
            WriteGateSelfRecovery.RememberStopped(recoveryKey, holderId, markerETag, recoveriesInARow);
    }

    private TimeSpan RemainingHandoffTime(Stopwatch handoffBudget)
    {
        var remaining = handoffOperationTimeout - handoffBudget.Elapsed;
        return remaining > TimeSpan.Zero
            ? remaining
            : throw new HandoffBudgetExhaustedException();
    }

    private sealed class HandoffBudgetExhaustedException()
        : TimeoutException("The write-gate handoff budget was exhausted.");

    private static async Task WaitForHandoffAsync(
        Func<CancellationToken, Task> operation,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        var task = operation(timeoutCts.Token);
        try
        {
            await task.WaitAsync(timeout, cancellationToken);
        }
        catch (Exception exception) when (exception is TimeoutException || cancellationToken.IsCancellationRequested)
        {
            timeoutCts.Cancel();
            ObserveLateFailure(task);
            throw;
        }
    }

    private static async Task<T> WaitForHandoffAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        var task = operation(timeoutCts.Token);
        try
        {
            return await task.WaitAsync(timeout, cancellationToken);
        }
        catch (Exception exception) when (exception is TimeoutException || cancellationToken.IsCancellationRequested)
        {
            timeoutCts.Cancel();
            ObserveLateFailure(task);
            throw;
        }
    }

    private static void ObserveLateFailure(Task task) =>
        _ = task.ContinueWith(
            completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    private void DisposeResources()
    {
        stopRenewingCts.Dispose();
        ownershipFence.Dispose();
    }
}

internal interface IWriteGateLeaseSession
{
    string LeaseId { get; }

    Task<WriteGateMarkerSnapshot> ReadMarkerAsync(CancellationToken cancellationToken);

    Task<ETag> WriteMarkerAsync(BinaryData content, ETag expectedETag, CancellationToken cancellationToken);

    Task RenewAsync(CancellationToken cancellationToken);

    Task ReleaseAsync(CancellationToken cancellationToken);
}

internal sealed record WriteGateMarkerSnapshot(BinaryData Content, ETag ETag);

/// <summary>A lease that a test took. <paramref name="FreshEmptyMarkerETag"/> is set when the blob was just created empty.</summary>
internal sealed record AcquiredWriteGateLease(IWriteGateLeaseSession Session, ETag? FreshEmptyMarkerETag);

internal sealed class AzureWriteGateLeaseSession(
    BlobClient blob,
    BlobLeaseClient lease,
    string leaseId) : IWriteGateLeaseSession
{
    public string LeaseId { get; } = leaseId;

    public async Task<WriteGateMarkerSnapshot> ReadMarkerAsync(CancellationToken cancellationToken)
    {
        var response = await blob.DownloadContentAsync(
            new BlobDownloadOptions
            {
                Conditions = new BlobRequestConditions { LeaseId = LeaseId },
            },
            cancellationToken);
        return new WriteGateMarkerSnapshot(response.Value.Content, response.Value.Details.ETag);
    }

    public async Task<ETag> WriteMarkerAsync(
        BinaryData content,
        ETag expectedETag,
        CancellationToken cancellationToken)
    {
        var response = await blob.UploadAsync(
            content,
            new BlobUploadOptions
            {
                Conditions = new BlobRequestConditions
                {
                    LeaseId = LeaseId,
                    IfMatch = expectedETag,
                },
                // The marker is JSON. Saying so lets storage tools show it as text.
                HttpHeaders = new BlobHttpHeaders { ContentType = "application/json" },
            },
            cancellationToken);
        return response.Value.ETag;
    }

    public async Task RenewAsync(CancellationToken cancellationToken) =>
        await lease.RenewAsync(cancellationToken: cancellationToken);

    public async Task ReleaseAsync(CancellationToken cancellationToken) =>
        await lease.ReleaseAsync(cancellationToken: cancellationToken);
}

internal enum WriteGateMarkerState
{
    LegacyClean,
    Clean,
    Active,
}

/// <param name="SilentEnds">
/// When holders ended without handing the gate back, within the 24 hours before <paramref name="UpdatedAtUtc"/>
/// (<see cref="WriteGateTakeOver"/>). Left out when there is none. A version that does not know it ignores it,
/// and drops it with its next write.
/// </param>
internal sealed record WriteGateMarker(
    [property: JsonPropertyName("version")] int Version,
    [property: JsonPropertyName("state")] WriteGateMarkerState State,
    [property: JsonPropertyName("holderId")] string? HolderId,
    [property: JsonPropertyName("updatedAtUtc")] DateTimeOffset? UpdatedAtUtc,
    [property: JsonPropertyName("silentEnds")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<DateTimeOffset>? SilentEnds = null);

internal static class WriteGateMarkerCodec
{
    private const int CurrentVersion = 1;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) },
    };

    internal static WriteGateMarker Parse(BinaryData content)
    {
        if (string.IsNullOrWhiteSpace(content.ToString()))
            return new WriteGateMarker(CurrentVersion, WriteGateMarkerState.LegacyClean, null, null);

        using var document = JsonDocument.Parse(content.ToMemory());
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new JsonException("The write-gate marker must be a JSON object.");
        var propertyNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in document.RootElement.EnumerateObject())
        {
            if (!propertyNames.Add(property.Name))
                throw new JsonException($"The write-gate marker repeats property '{property.Name}'.");
        }

        var marker = document.RootElement.Deserialize<WriteGateMarker>(JsonOptions)
            ?? throw new JsonException("The write-gate marker was null.");
        if (marker.Version != CurrentVersion)
            throw new FormatException($"Unsupported write-gate marker version {marker.Version}.");
        if (marker.State is not (WriteGateMarkerState.Clean or WriteGateMarkerState.Active))
            throw new FormatException($"Unsupported write-gate marker state '{marker.State}'.");
        if (string.IsNullOrWhiteSpace(marker.HolderId) || marker.UpdatedAtUtc is null)
            throw new FormatException("The write-gate marker is missing holder or timestamp evidence.");

        return marker;
    }

    internal static BinaryData Active(
        string holderId, DateTimeOffset updatedAtUtc, IReadOnlyList<DateTimeOffset>? silentEnds = null) =>
        Serialize(WriteGateMarkerState.Active, holderId, updatedAtUtc, silentEnds);

    internal static BinaryData Clean(
        string holderId, DateTimeOffset updatedAtUtc, IReadOnlyList<DateTimeOffset>? silentEnds = null) =>
        Serialize(WriteGateMarkerState.Clean, holderId, updatedAtUtc, silentEnds);

    private static BinaryData Serialize(
        WriteGateMarkerState state,
        string holderId,
        DateTimeOffset updatedAtUtc,
        IReadOnlyList<DateTimeOffset>? silentEnds)
    {
        var recent = WriteGateTakeOver.Recent(silentEnds ?? [], updatedAtUtc);
        return BinaryData.FromBytes(JsonSerializer.SerializeToUtf8Bytes(
            new WriteGateMarker(CurrentVersion, state, holderId, updatedAtUtc, recent.Count == 0 ? null : recent),
            JsonOptions));
    }
}

/// <summary>
/// A conservative local proof derived from the start of the last Azure-confirmed acquire or
/// renewal. The fence expires one renewal interval early, leaving a full interval between the
/// last permitted write and Azure's lease expiry even if the holder is then suspended.
/// </summary>
internal sealed class LeaseOwnershipFence : IDisposable
{
    private readonly TimeProvider timeProvider;
    private readonly TimeSpan maximumConfirmationAge;
    private readonly CancellationTokenSource lostCts = new();
    private readonly ITimer? expiry;
    private long confirmationStarted;

    /// <param name="loseWhenExpired">
    /// True: <see cref="LostToken"/> fires by itself when the proof expires. False: only when a renewal fails or a
    /// caller asks.
    /// </param>
    internal LeaseOwnershipFence(
        TimeProvider timeProvider,
        TimeSpan leaseDuration,
        TimeSpan renewInterval,
        long confirmationStarted,
        bool loseWhenExpired = false)
    {
        this.timeProvider = timeProvider;
        maximumConfirmationAge = leaseDuration - renewInterval;
        this.confirmationStarted = confirmationStarted;
        if (loseWhenExpired)
        {
            expiry = timeProvider.CreateTimer(
                _ => LoseWhenExpired(), state: null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            expiry.Change(maximumConfirmationAge, Timeout.InfiniteTimeSpan);
        }
    }

    internal CancellationToken LostToken => lostCts.Token;

    internal void Confirm(long started)
    {
        if (!lostCts.IsCancellationRequested)
            Interlocked.Exchange(ref confirmationStarted, started);
    }

    internal void EnsureOwnership()
    {
        var confirmedAt = Interlocked.Read(ref confirmationStarted);
        if (lostCts.IsCancellationRequested
            || timeProvider.GetElapsedTime(confirmedAt, timeProvider.GetTimestamp()) >= maximumConfirmationAge)
        {
            Lose();
            throw new OperationCanceledException(
                "The write-gate lease is no longer proven current; replication stopped before shared or local mutation.",
                LostToken);
        }
    }

    internal void Lose()
    {
        if (!lostCts.IsCancellationRequested)
            lostCts.Cancel();
    }

    /// <summary>On a timer thread, where an exception would end the process: nothing may escape.</summary>
    private void LoseWhenExpired()
    {
        try
        {
            var left = maximumConfirmationAge
                       - timeProvider.GetElapsedTime(Interlocked.Read(ref confirmationStarted), timeProvider.GetTimestamp());
            if (left <= TimeSpan.Zero)
                Lose();
            else
                expiry!.Change(left, Timeout.InfiniteTimeSpan); // renewed since: look again when that proof expires
        }
        catch
        {
            // The fence was disposed meanwhile, or a callback of the token failed. The token itself has fired.
        }
    }

    public void Dispose()
    {
        expiry?.Dispose();
        lostCts.Dispose();
    }
}
