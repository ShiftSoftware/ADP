namespace ShiftSoftware.ADP.Hawta;

/// <summary>
/// A place the pump sends a table's rows to. Cosmos is built in: a source that sets
/// <see cref="SnapshotSource.Families"/> uses it. A host adds any other destination by implementing
/// this interface and setting <see cref="SnapshotSource.Destination"/>.
///
/// <para>The pump (<see cref="SnapshotReplicator"/>) owns the queue, the failure ledger, the time and
/// batch bounds, the dry run and the run report. The destination decides what each row needs, sends
/// it, and owns the stamp recorded on the row (<c>_ReplicationStamp</c>). The pump never reads the
/// stamp's content.</para>
///
/// <para>One instance serves one table: every source of the table sets the same instance.</para>
/// </summary>
public interface IReplicationDestination
{
    /// <summary>Shown in events, in the dry run's operations and in the run report.</summary>
    string Name { get; }

    /// <summary>
    /// Returns one plan per row, in the same order. The pump calls it once per batch, on its own
    /// thread, never twice at the same time. A row's stamp is <see cref="DirtyRow.ReplicationStamp"/>:
    /// whatever this destination recorded last time, or null.
    ///
    /// <para>Do not throw for a problem of the service: return <see cref="ReplicationPlan.Hold"/> (or
    /// <see cref="ReplicationPlan.Fail"/> with <see cref="ReplicationFault.Service"/>). When a batch
    /// throws, the pump plans it again one row at a time, and a row that throws while others plan is
    /// charged an attempt as the row's own fault.</para>
    /// </summary>
    ValueTask<IReadOnlyList<ReplicationPlan>> PlanAsync(
        IReadOnlyList<DirtyRow> rows,
        ReplicationPlanContext context,
        CancellationToken cancellationToken);

    /// <summary>
    /// Sends one row that was planned with <see cref="ReplicationPlan.Send"/>. Up to
    /// <see cref="SnapshotReplicatorOptions.MaxInFlightRows"/> calls run at the same time, so this
    /// must be thread-safe, and truly asynchronous: a call that blocks holds the pump's own thread,
    /// so neither the rows in flight nor the time limit can help. Call
    /// <see cref="ReplicationSendContext.EnsureOwnership"/> before each remote call.
    ///
    /// <para>Return a failure instead of throwing, and say whose fault it is: a timeout, a server
    /// error, throttling or an unreachable service is <see cref="ReplicationFault.Service"/>. An
    /// exception that escapes counts as the row's own fault, so during an outage the rows of the
    /// first batch would use an attempt every cycle and be parked after
    /// <see cref="SnapshotStore.MaxReplicationAttempts"/> cycles.</para>
    /// </summary>
    Task<ReplicationSendResult> SendAsync(
        DirtyRow row,
        ReplicationPlan plan,
        ReplicationSendContext context,
        CancellationToken cancellationToken);

    /// <summary>
    /// Rows to send again even when nothing changed, for example a nightly full. The agent loop asks
    /// in every cycle in which it pumps the table (a cycle in which one of the table's sources ran),
    /// before the drain, and applies each pass with <see cref="SnapshotStore.ForceReplication"/>.
    /// Asking again for a pass already applied changes nothing.
    ///
    /// <para>The pass is kept in the write database, which is rebuilt from the publish at every
    /// process start; the rows it queued come back from the publish, but the pass does not. So return
    /// the pass until the next one replaces it, not only during the window it started in: after a
    /// restart, the rows not yet sent are then forced again before the next drain.</para>
    /// </summary>
    IReadOnlyList<ReplicationForcedPass> ForcedPasses(DateTimeOffset now) => [];
}

/// <summary>What the destination decided for one row.</summary>
public enum ReplicationPlanKind
{
    /// <summary>Send the row with <see cref="IReplicationDestination.SendAsync"/>.</summary>
    Send,

    /// <summary>Nothing to send. Record success with <see cref="ReplicationPlan.Stamp"/>.</summary>
    Done,

    /// <summary>Leave the row queued. Nothing is recorded and no attempt is used.</summary>
    Hold,

    /// <summary>The row cannot be sent. Record a failure with <see cref="ReplicationPlan.Fault"/>.</summary>
    Fail,
}

/// <summary>Whose fault a failure is. It decides whether the failure uses one of the row's attempts.</summary>
public enum ReplicationFault
{
    /// <summary>
    /// The row's own fault, for example data the service refuses. It uses one of the row's
    /// <see cref="SnapshotStore.MaxReplicationAttempts"/> attempts. The default when unsure.
    /// </summary>
    Row,

    /// <summary>
    /// The service's fault: throttling, a timeout, a server error, an outage. It is recorded on the
    /// row but uses no attempt, so the row retries until the service recovers and is never parked
    /// for it.
    /// </summary>
    Service,
}

/// <summary>A destination's decision for one row. Create it with the static methods.</summary>
public sealed class ReplicationPlan
{
    private ReplicationPlan(
        ReplicationPlanKind kind,
        object? payload,
        string? stamp,
        bool excluded,
        string? reason,
        ReplicationFault fault,
        IReadOnlyList<ReplicationIntent> writes,
        IReadOnlyList<ReplicationIntent> deletes)
    {
        Kind = kind;
        Payload = payload;
        Stamp = stamp;
        Excluded = excluded;
        Reason = reason;
        Fault = fault;
        Writes = writes;
        Deletes = deletes;
    }

    public ReplicationPlanKind Kind { get; }

    /// <summary>The destination's own data for <see cref="IReplicationDestination.SendAsync"/>. Send plans only.</summary>
    public object? Payload { get; }

    /// <summary>The stamp recorded on success. Done plans only; a send returns its own.</summary>
    public string? Stamp { get; }

    /// <summary>
    /// The row is not for this destination (for Cosmos: it matches no family). Counted as excluded in
    /// the run report. A Send plan can carry it too, when sending removes what the row had before.
    /// </summary>
    public bool Excluded { get; }

    /// <summary>Why a Hold plan holds the row, or the error of a Fail plan.</summary>
    public string? Reason { get; }

    /// <summary>Whose fault a Fail plan is.</summary>
    public ReplicationFault Fault { get; }

    /// <summary>The remote writes a Send plan intends. Only the dry run reads them.</summary>
    public IReadOnlyList<ReplicationIntent> Writes { get; }

    /// <summary>The remote deletes a Send plan intends. Only the dry run reads them.</summary>
    public IReadOnlyList<ReplicationIntent> Deletes { get; }

    /// <summary>
    /// Send the row. <paramref name="writes"/> and <paramref name="deletes"/> describe the remote
    /// operations for the dry run (<c>meta.ReconOps</c>); deletes are listed first there.
    /// </summary>
    public static ReplicationPlan Send(
        object? payload,
        IReadOnlyList<ReplicationIntent>? writes = null,
        IReadOnlyList<ReplicationIntent>? deletes = null,
        bool excluded = false) =>
        new(ReplicationPlanKind.Send, payload, stamp: null, excluded, reason: null, ReplicationFault.Row,
            writes ?? [], deletes ?? []);

    /// <summary>Nothing to send. The row is recorded as replicated with this stamp.</summary>
    public static ReplicationPlan Done(string? stamp, bool excluded = false) =>
        new(ReplicationPlanKind.Done, payload: null, stamp, excluded, reason: null, ReplicationFault.Row, [], []);

    /// <summary>
    /// Leave the row queued, for a reason of the destination's own. Nothing is recorded: no stamp,
    /// no error, no attempt. The row is planned again in the next drain. Also the right answer for
    /// every row while the destination already knows its service is down: a failure would write an
    /// error to each row in the queue, every cycle.
    /// </summary>
    public static ReplicationPlan Hold(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return new(ReplicationPlanKind.Hold, payload: null, stamp: null, excluded: false, reason,
            ReplicationFault.Row, [], []);
    }

    /// <summary>The row cannot be sent. Recorded as a failed attempt with this error.</summary>
    public static ReplicationPlan Fail(string error, ReplicationFault fault = ReplicationFault.Row)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(error);
        return new(ReplicationPlanKind.Fail, payload: null, stamp: null, excluded: false, error, fault, [], []);
    }
}

/// <summary>
/// One remote operation a Send plan intends, as the dry run writes it to <c>meta.ReconOps</c>:
/// <paramref name="Target"/> goes to the <c>Family</c> column, <paramref name="Operation"/> to
/// <c>Op</c>, <paramref name="Id"/> to <c>CosmosId</c>, <paramref name="Route"/> to
/// <c>PartitionKey</c> and <paramref name="Hash"/> to <c>DocHash</c>. The column names come from
/// Cosmos, the first destination.
/// </summary>
public sealed record ReplicationIntent(
    string Target,
    string Operation,
    string? Id = null,
    string? Route = null,
    string? Hash = null);

/// <summary>What happened when one row was sent. Create it with the static methods.</summary>
public sealed class ReplicationSendResult
{
    private ReplicationSendResult(
        bool succeeded,
        string? stamp,
        string? error,
        ReplicationFault fault,
        bool remoteAttempted,
        ReplicationSendTally tally)
    {
        Succeeded = succeeded;
        Stamp = stamp;
        Error = error;
        Fault = fault;
        RemoteAttempted = remoteAttempted;
        Tally = tally;
    }

    public bool Succeeded { get; }

    /// <summary>The stamp recorded on the row. It may be known only after sending, for example an id the service returns.</summary>
    public string? Stamp { get; }

    public string? Error { get; }
    public ReplicationFault Fault { get; }

    /// <summary>
    /// False when nothing reached the service (for example the request could not be built). The pump
    /// stops a drain when every row that reached the service failed, and these rows do not count.
    /// </summary>
    public bool RemoteAttempted { get; }

    public ReplicationSendTally Tally { get; }

    public static ReplicationSendResult Sent(
        string? stamp,
        ReplicationSendTally tally = default,
        bool remoteAttempted = true) =>
        new(true, stamp, error: null, ReplicationFault.Row, remoteAttempted, tally);

    public static ReplicationSendResult Failed(
        string error,
        ReplicationFault fault,
        bool remoteAttempted = true,
        ReplicationSendTally tally = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(error);
        return new(false, stamp: null, error, fault, remoteAttempted, tally);
    }
}

/// <summary>
/// What one send did, for the run report (<see cref="ReplicationRunResult"/> and <c>meta.PumpRuns</c>):
/// remote writes and deletes, request charge, throttled requests, the retry-after the service asked
/// for, and the time spent in remote calls.
/// </summary>
public readonly record struct ReplicationSendTally(
    int Writes = 0,
    int Deletes = 0,
    double RequestCharge = 0,
    int ThrottledRequests = 0,
    TimeSpan RetryAfter = default,
    TimeSpan RemoteTime = default);

/// <summary>What a destination is told when it plans a batch.</summary>
public sealed class ReplicationPlanContext
{
    /// <summary>The pump creates it; public so a destination's own tests can.</summary>
    public ReplicationPlanContext(SnapshotTableDefinition table, bool dryRun)
    {
        Table = table;
        DryRun = dryRun;
    }

    public SnapshotTableDefinition Table { get; }

    /// <summary>True when nothing will be sent: the plans only feed <c>meta.ReconOps</c>.</summary>
    public bool DryRun { get; }
}

/// <summary>What a destination is given when it sends a row.</summary>
public sealed class ReplicationSendContext
{
    private readonly Action? ownershipGuard;

    /// <summary>The pump creates it; public so a destination's own tests can.</summary>
    public ReplicationSendContext(SnapshotTableDefinition table, Action? ownershipGuard = null)
    {
        Table = table;
        this.ownershipGuard = ownershipGuard;
    }

    public SnapshotTableDefinition Table { get; }

    /// <summary>
    /// Throws <see cref="ReplicationOwnershipLostException"/> when this process may no longer write
    /// (the write gate was lost). Call it before each remote call, and do not catch that exception:
    /// the pump stops the whole drain on it and records nothing for the rows in flight.
    /// </summary>
    public void EnsureOwnership() => EnsureOwnership(ownershipGuard);

    internal static void EnsureOwnership(Action? guard)
    {
        try
        {
            guard?.Invoke();
        }
        catch (ReplicationOwnershipLostException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw new ReplicationOwnershipLostException(exception);
        }
    }
}

/// <summary>
/// The pump could not prove it still owns the write gate. Never a row failure: the pump stops the
/// drain and records nothing for the rows in flight. A destination may throw it too, when a fence of
/// its own says this process must stop writing.
/// </summary>
public sealed class ReplicationOwnershipLostException : Exception
{
    public ReplicationOwnershipLostException(Exception innerException)
        : base("Replication ownership could not be proven.", innerException)
    {
    }
}

/// <summary>
/// A request to send rows again even when nothing changed. <paramref name="Scope"/> is a
/// <c>_SourceScope</c> value, or null for every row of the table. Rows that went through the pump
/// at or after <paramref name="NotReplicatedSince"/> are left alone, so asking again changes
/// nothing for rows already sent. An offset, not a bare date and time, so a window kept in local
/// time cannot be read as UTC.
/// </summary>
public sealed record ReplicationForcedPass(string? Scope, DateTimeOffset NotReplicatedSince);

/// <summary>
/// A host's destination failed as a whole: it could not plan any row of a batch. The rows stay
/// queued and no attempt is used. The agent loop keeps such a failure to the destination's table;
/// <see cref="Exception.InnerException"/> is what the destination threw.
/// </summary>
public sealed class ReplicationDestinationFailedException : Exception
{
    public ReplicationDestinationFailedException(string destinationName, Exception innerException)
        : base($"Destination '{destinationName}' failed: {innerException.Message}", innerException)
    {
        DestinationName = destinationName;
    }

    public string DestinationName { get; }
}
