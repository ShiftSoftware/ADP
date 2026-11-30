using System.Diagnostics;

namespace ShiftSoftware.ADP.Hawta;

public sealed class SnapshotReplicatorOptions
{
    public required SnapshotTableDefinition Table { get; init; }

    /// <summary>Where the table's rows go. One instance per table.</summary>
    public required IReplicationDestination Destination { get; init; }

    /// <summary>
    /// Dirty rows loaded per batch. For a destination that reads groups (Cosmos grouped families),
    /// distinct dirty group keys per batch; a selected group loads all of its rows.
    /// </summary>
    public int BatchSize { get; init; } = 1000;

    /// <summary>
    /// Maximum rows (or groups) being sent at the same time. Default 1 keeps the strict order:
    /// send one row, record it, then start the next. Bookkeeping is always done by the pump's own
    /// thread, one transaction per wave of rows.
    /// </summary>
    public int MaxInFlightRows { get; init; } = 1;

    /// <summary>
    /// Optional write-gate check. It runs before each row is admitted, before each remote call (the
    /// destination calls it through <see cref="ReplicationSendContext.EnsureOwnership"/>), and right
    /// before each bookkeeping transaction begins and commits. It must throw when this process no
    /// longer owns the gate. A throw stops admission, cancels the rows in flight, and is re-thrown.
    /// </summary>
    public Action? OwnershipGuard { get; init; }

    /// <summary>
    /// Plan every queued row and write the intended operations to <c>meta.ReconOps</c>. Nothing is
    /// sent and nothing is recorded on the rows. Because nothing is recorded, a dry run pages the
    /// whole queue itself and returns <c>HasMore = false</c>.
    /// </summary>
    public bool DryRun { get; init; }

    /// <summary>Dry run only: delete the table's earlier recon ops first, so repeated dry runs do not pile up.</summary>
    public bool PruneReconOps { get; init; } = true;

    /// <summary>Run id for the recon ops. Null = a new GUID per run.</summary>
    public string? RunId { get; init; }

    /// <summary>
    /// Read rows (or groups) with a key strictly above this one. A drain passes the previous batch's
    /// <see cref="ReplicationRunResult.LastPrimaryKey"/>, so a row that failed is not read again in the
    /// same drain and does not use up its attempts in one cycle. Null = from the start.
    /// </summary>
    public string? AfterPrimaryKey { get; init; }

    /// <summary>
    /// Stop admitting rows once this much time has passed since the drain (or the single batch)
    /// started. Rows already being sent finish; nothing in flight is cancelled. Rows read but not
    /// started stay queued with nothing recorded, and the drain stops with
    /// <see cref="ReplicationDrainStop.TimeLimit"/>. Null = no limit.
    /// </summary>
    public TimeSpan? TimeLimit { get; init; }

    /// <summary>
    /// Read only rows whose <c>_SourceScope</c> is in this list. Rows of other scopes stay queued and
    /// are not read. Null = every row. Not supported for a destination that reads groups.
    /// </summary>
    public IReadOnlyCollection<string>? Scopes { get; init; }

    /// <summary>The clock for <see cref="TimeLimit"/>.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    internal SnapshotReplicatorOptions ForBatch(string runId, string? afterPrimaryKey, bool pruneReconOps) => new()
    {
        Table = Table,
        Destination = Destination,
        BatchSize = BatchSize,
        MaxInFlightRows = MaxInFlightRows,
        OwnershipGuard = OwnershipGuard,
        DryRun = DryRun,
        PruneReconOps = pruneReconOps,
        RunId = runId,
        AfterPrimaryKey = afterPrimaryKey,
        TimeLimit = TimeLimit,
        Scopes = Scopes,
        TimeProvider = TimeProvider,
    };
}

/// <summary>Outcome of one pump batch.</summary>
public sealed record ReplicationRunResult(
    string RunId,
    bool DryRun,
    int RowsRead,
    int Upserted,
    int Deleted,
    int Excluded,
    int Failed,
    /// <summary>True when a bounded probe found another dirty row above this batch's cursor.</summary>
    bool HasMore,
    /// <summary>The batch's highest <c>_PrimaryKey</c> — the drain cursor. Null when the batch was empty.</summary>
    string? LastPrimaryKey = null,
    /// <summary>Rows that required NO remote call (replication-excluded, unchanged, or a tombstone that was never replicated).</summary>
    int NoOpRows = 0,
    /// <summary>Rows for which at least one remote operation started.</summary>
    int RemoteAttemptedRows = 0,
    /// <summary>Remotely attempted rows whose remote operations failed.</summary>
    int RemoteFailedRows = 0,
    /// <summary>Highest number of rows being sent at the same time.</summary>
    int MaxObservedInFlightRows = 0,
    double RequestCharge = 0,
    int ThrottledRequests = 0,
    TimeSpan RetryAfter = default,
    /// <summary>Time spent in remote calls. The name comes from Cosmos, the first destination.</summary>
    TimeSpan CosmosOperationTime = default,
    TimeSpan BookkeepingTime = default,
    /// <summary>Committed DuckDB transactions containing terminal row outcomes.</summary>
    int BookkeepingTransactions = 0,
    /// <summary>Terminal outcomes included in committed DuckDB transactions.</summary>
    int BookkeepingOutcomeRows = 0,
    /// <summary>Largest terminal-outcome group committed in one DuckDB transaction.</summary>
    int MaxRowsPerBookkeepingTransaction = 0,
    /// <summary>Distinct aggregate keys selected in this batch (zero for row reads).</summary>
    int GroupsRead = 0,
    /// <summary>All source rows loaded set-wise for the selected groups (zero for row reads).</summary>
    int SourceRowsLoaded = 0,
    /// <summary>Group plans computed in this batch (zero for row reads).</summary>
    int GroupsRecomputed = 0,
    /// <summary>Rows the destination left queued (<see cref="ReplicationPlanKind.Hold"/>). Nothing was recorded for them.</summary>
    int Held = 0,
    /// <summary>Rows read but not started because the time limit was reached. Nothing was recorded for them.</summary>
    int Postponed = 0);

public enum ReplicationDrainStop
{
    /// <summary>The queue ran dry — the normal outcome.</summary>
    QueueEmpty,
    /// <summary>Every row that attempted a remote op failed: treated as systemic, not per-row poison.</summary>
    SystemicFailure,
    /// <summary>The per-drain batch bound was reached; the rest rolls to the next drain.</summary>
    BatchBound,
    /// <summary>The cursor scan ended, but failed or held rows remain eligible for a later retry.</summary>
    RetryPending,
    /// <summary>The time limit was reached; the rest rolls to the next drain.</summary>
    TimeLimit,
}

/// <summary>Outcome of a full drain (many batches).</summary>
public sealed record ReplicationDrainResult(
    string RunId,
    bool DryRun,
    int Batches,
    int RowsRead,
    int Upserted,
    int Deleted,
    int Excluded,
    int Failed,
    bool Drained,
    ReplicationDrainStop Stopped,
    int RemoteAttemptedRows = 0,
    int RemoteFailedRows = 0,
    int MaxObservedInFlightRows = 0,
    double RequestCharge = 0,
    int ThrottledRequests = 0,
    TimeSpan RetryAfter = default,
    TimeSpan CosmosOperationTime = default,
    TimeSpan BookkeepingTime = default,
    int BookkeepingTransactions = 0,
    int BookkeepingOutcomeRows = 0,
    int MaxRowsPerBookkeepingTransaction = 0,
    int GroupsRead = 0,
    int SourceRowsLoaded = 0,
    int GroupsRecomputed = 0,
    /// <summary>
    /// Rows still unreplicated but past the attempt limit — invisible to the drain's own
    /// dirty predicate, so a drain can report an empty queue while these sit permanently
    /// undelivered. Surfaced per drain because the same rows also block a cold start from
    /// deferring the table (the manifest's pending count is attempts-blind on purpose):
    /// one poison row silently costs the table its deferral until an operator resets the
    /// ledger or the source ships a content change.
    /// </summary>
    int DeadLettered = 0,
    /// <summary>Rows the destination left queued in this drain.</summary>
    int Held = 0,
    /// <summary>Rows read but not started because the time limit was reached.</summary>
    int Postponed = 0);

/// <summary>
/// The pump, for any destination. Loads a batch through the dirty predicate (capturing each row's
/// <c>_ReplicationModified</c>), asks the destination to plan it, sends the rows that need sending
/// with bounded concurrency, and records each outcome: on success the CAPTURED value becomes
/// <c>_LastReplicationDate</c> and the destination's stamp is stored; on failure the error goes to
/// the per-row ledger, which parks the row after <see cref="SnapshotStore.MaxReplicationAttempts"/>
/// failures that were the row's fault. Retry needs no queue of its own: the dirty predicate is the
/// queue.
/// </summary>
public sealed class SnapshotReplicator
{
    private readonly IReplicationStateStore store;
    private readonly SemaphoreSlim runLock = new(1, 1);

    public SnapshotReplicator(SnapshotStore store)
        : this(new SnapshotReplicationStateStore(store))
    {
    }

    internal SnapshotReplicator(IReplicationStateStore store)
    {
        this.store = store;
    }

    /// <summary>
    /// Drains a table's dirty queue: repeated <see cref="RunOnceAsync"/> batches, paged by
    /// primary-key cursor so a row that FAILS is not re-read (and its attempt ledger not
    /// re-burned) inside the same drain — failed rows retry on the next drain, which is what
    /// the cross-run ledger was designed for. Stops on an all-attempted-and-failed batch
    /// (systemic failure, not per-row poison), at <paramref name="maxBatches"/>, and at
    /// <see cref="SnapshotReplicatorOptions.TimeLimit"/>.
    /// <para>Every caller drains through THIS method — a hand-rolled loop in a drill harness
    /// would rehearse different outage behavior than production, which is worse than no
    /// drill.</para>
    /// </summary>
    public async Task<ReplicationDrainResult> DrainAsync(
        SnapshotReplicatorOptions options,
        int maxBatches = 100,
        Action<ReplicationRunResult>? onBatch = null,
        CancellationToken cancellationToken = default)
    {
        if (maxBatches <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxBatches), "The drain batch bound must be positive.");

        await runLock.WaitAsync(cancellationToken);
        try
        {
            return await DrainCoreAsync(options, maxBatches, onBatch, cancellationToken);
        }
        finally
        {
            runLock.Release();
        }
    }

    public async Task<ReplicationRunResult> RunOnceAsync(
        SnapshotReplicatorOptions options,
        CancellationToken cancellationToken = default)
    {
        await runLock.WaitAsync(cancellationToken);
        try
        {
            ValidateOptions(options);
            return await RunOnceCoreAsync(options, TimeLimitCheck(options), cancellationToken);
        }
        finally
        {
            runLock.Release();
        }
    }

    private async Task<ReplicationDrainResult> DrainCoreAsync(
        SnapshotReplicatorOptions options,
        int maxBatches,
        Action<ReplicationRunResult>? onBatch,
        CancellationToken cancellationToken)
    {
        ValidateOptions(options);
        var timeUp = TimeLimitCheck(options);

        int batches = 0, rowsRead = 0, upserted = 0, deleted = 0, excluded = 0, failed = 0;
        int remoteAttempted = 0, remoteFailed = 0, highWater = 0, throttled = 0;
        int bookkeepingTransactions = 0, bookkeepingOutcomeRows = 0, maxRowsPerBookkeepingTransaction = 0;
        int groupsRead = 0, sourceRowsLoaded = 0, groupsRecomputed = 0, held = 0, postponed = 0;
        double requestCharge = 0;
        TimeSpan retryAfter = default, remoteTime = default, bookkeepingTime = default;
        var drained = true;
        var stopped = ReplicationDrainStop.QueueEmpty;
        var scanHasMore = false;
        string? cursor = options.AfterPrimaryKey;
        string runId = options.RunId ?? Guid.NewGuid().ToString("N");

        while (batches < maxBatches)
        {
            if (timeUp is not null && timeUp())
            {
                drained = false;
                stopped = ReplicationDrainStop.TimeLimit;
                break;
            }

            var result = await RunOnceCoreAsync(
                options.ForBatch(runId, cursor, options.PruneReconOps && batches == 0),
                timeUp,
                cancellationToken);

            batches++;
            rowsRead += result.RowsRead;
            upserted += result.Upserted;
            deleted += result.Deleted;
            excluded += result.Excluded;
            failed += result.Failed;
            remoteAttempted += result.RemoteAttemptedRows;
            remoteFailed += result.RemoteFailedRows;
            highWater = Math.Max(highWater, result.MaxObservedInFlightRows);
            requestCharge += result.RequestCharge;
            throttled += result.ThrottledRequests;
            retryAfter += result.RetryAfter;
            remoteTime += result.CosmosOperationTime;
            bookkeepingTime += result.BookkeepingTime;
            bookkeepingTransactions += result.BookkeepingTransactions;
            bookkeepingOutcomeRows += result.BookkeepingOutcomeRows;
            maxRowsPerBookkeepingTransaction = Math.Max(
                maxRowsPerBookkeepingTransaction,
                result.MaxRowsPerBookkeepingTransaction);
            groupsRead += result.GroupsRead;
            sourceRowsLoaded += result.SourceRowsLoaded;
            groupsRecomputed += result.GroupsRecomputed;
            held += result.Held;
            postponed += result.Postponed;
            cursor = result.LastPrimaryKey;
            onBatch?.Invoke(result);
            cancellationToken.ThrowIfCancellationRequested();
            scanHasMore = result.HasMore;

            // Planning failures, held rows and no-op rows are deliberately outside this comparison.
            // A total remote outage must still break even when any of them appears in the batch.
            if (result.RemoteAttemptedRows > 0
                && result.RemoteFailedRows == result.RemoteAttemptedRows)
            {
                drained = false;
                stopped = ReplicationDrainStop.SystemicFailure;
                break;
            }

            // The time limit was reached inside this batch: the rows it did not start wait for the
            // next drain.
            if (result.Postponed > 0)
            {
                drained = false;
                stopped = ReplicationDrainStop.TimeLimit;
                break;
            }

            if (!result.HasMore)
                break;

            if (batches >= maxBatches)
            {
                drained = false;
                stopped = ReplicationDrainStop.BatchBound;
            }

            cancellationToken.ThrowIfCancellationRequested();
        }

        if (!options.DryRun && stopped != ReplicationDrainStop.SystemicFailure)
        {
            // HasMore describes only the forward cursor. A bounded probe from the beginning
            // distinguishes a truly empty dirty queue from failed rows intentionally left
            // behind the cursor for the next drain.
            cancellationToken.ThrowIfCancellationRequested();
            var dirtyRowRemains = ReadDirty(options, afterPrimaryKey: null, limit: 1).Count > 0;
            if (!dirtyRowRemains)
            {
                drained = true;
                stopped = ReplicationDrainStop.QueueEmpty;
            }
            else if (!scanHasMore && stopped != ReplicationDrainStop.TimeLimit)
            {
                drained = false;
                stopped = ReplicationDrainStop.RetryPending;
            }
        }

        // Counted at drain end so failures that just crossed the attempt limit are included.
        // One cheap scan; what it buys is the settled-vs-drained divergence being visible in
        // the run report instead of only in a cold start that unexpectedly loads the table.
        cancellationToken.ThrowIfCancellationRequested();
        var deadLettered = (int)store.CountDeadLetteredRows(options.Table);

        return new ReplicationDrainResult(
            runId, options.DryRun, batches, rowsRead, upserted, deleted, excluded, failed, drained, stopped,
            remoteAttempted, remoteFailed, highWater, requestCharge, throttled, retryAfter, remoteTime,
            bookkeepingTime, bookkeepingTransactions, bookkeepingOutcomeRows,
            maxRowsPerBookkeepingTransaction, groupsRead, sourceRowsLoaded, groupsRecomputed,
            deadLettered, held, postponed);
    }

    private async Task<ReplicationRunResult> RunOnceCoreAsync(
        SnapshotReplicatorOptions options,
        Func<bool>? timeUp,
        CancellationToken cancellationToken)
    {
        ValidateOptions(options);

        var runId = options.RunId ?? Guid.NewGuid().ToString("N");
        var grouped = Grouped(options.Destination);
        if (options.DryRun)
        {
            // A Deferred table's rows are not resident, so its dirty queue reads as EMPTY here
            // — and a dry-run that emits zero intended ops while the manifest records thousands
            // pending would be read as "all settled", which is the opposite of the truth.
            // Refuse instead, the same posture as recon. The WET path deliberately has no such
            // check: a deferred table's wet no-op is truthful (the skip rule already proved
            // nothing is owed, or the loop is warning that something is).
            if (store.ReadResidency(options.Table) == SnapshotResidency.Deferred)
            {
                throw new InvalidOperationException(
                    $"Table '{options.Table.Name}' is Deferred — its rows live only in the published copy, " +
                    "so a dry-run over the write database would emit an empty intended-ops list that reads " +
                    "as 'all settled' whatever is actually owed. Hydrate the table first (ship a content " +
                    "change, or restart so cold start re-evaluates residency), then re-run the dry-run.");
            }

            return grouped is null
                ? await ExecuteDryRunAsync(runId, options, cancellationToken)
                : await ExecuteGroupedDryRunAsync(runId, options, grouped, cancellationToken);
        }

        if (grouped is not null)
            return await RunGroupedOnceAsync(runId, options, grouped, timeUp, cancellationToken);

        cancellationToken.ThrowIfCancellationRequested();
        var batch = ReadDirty(options, options.AfterPrimaryKey, options.BatchSize);
        var hasMore = batch.Count == options.BatchSize
                      && ReadDirty(options, batch[^1].PrimaryKey, 1).Count > 0;
        var plans = await PlanWetAsync(
            options.Destination, batch, new ReplicationPlanContext(options.Table, dryRun: false), cancellationToken);
        var work = new List<WorkItem>(batch.Count);
        for (var index = 0; index < batch.Count; index++)
            work.Add(new WorkItem(batch[index], plans[index], [batch[index]]));
        var execution = await ExecuteWetBatchAsync(work, options, timeUp, cancellationToken);

        return new ReplicationRunResult(
            runId,
            DryRun: false,
            batch.Count,
            execution.Upserted,
            execution.Deleted,
            execution.Excluded,
            execution.Failed,
            HasMore: hasMore,
            LastPrimaryKey: batch.Count > 0 ? batch[^1].PrimaryKey : null,
            execution.NoOpRows,
            execution.RemoteAttemptedRows,
            execution.RemoteFailedRows,
            execution.MaxObservedInFlightRows,
            execution.RequestCharge,
            execution.ThrottledRequests,
            execution.RetryAfter,
            execution.RemoteTime,
            execution.BookkeepingTime,
            execution.BookkeepingTransactions,
            execution.BookkeepingOutcomeRows,
            execution.MaxRowsPerBookkeepingTransaction,
            Held: execution.Held,
            Postponed: execution.Postponed);
    }

    private async Task<ReplicationRunResult> RunGroupedOnceAsync(
        string runId,
        SnapshotReplicatorOptions options,
        IGroupedReplicationDestination grouped,
        Func<bool>? timeUp,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var page = store.ReadReplicationGroups(
            options.Table,
            grouped.Grouping!,
            options.AfterPrimaryKey,
            options.BatchSize,
            dirtyGroupsOnly: true);
        var plans = await PlanGroupsAsync(
            grouped, page.Groups, new ReplicationPlanContext(options.Table, dryRun: false), cancellationToken);
        var work = new List<WorkItem>(page.Groups.Count);
        for (var index = 0; index < page.Groups.Count; index++)
        {
            var dirtyRows = page.Groups[index].DirtyRows;
            work.Add(new WorkItem(dirtyRows[0], plans[index], dirtyRows));
        }

        var execution = await ExecuteWetBatchAsync(work, options, timeUp, cancellationToken);
        var dirtyRowsRead = page.Groups.Sum(group => group.DirtyRows.Count);

        return new ReplicationRunResult(
            runId,
            DryRun: false,
            RowsRead: dirtyRowsRead,
            execution.Upserted,
            execution.Deleted,
            execution.Excluded,
            execution.Failed,
            HasMore: page.HasMore,
            LastPrimaryKey: page.LastGroupKey,
            execution.NoOpRows,
            execution.RemoteAttemptedRows,
            execution.RemoteFailedRows,
            execution.MaxObservedInFlightRows,
            execution.RequestCharge,
            execution.ThrottledRequests,
            execution.RetryAfter,
            execution.RemoteTime,
            execution.BookkeepingTime,
            execution.BookkeepingTransactions,
            execution.BookkeepingOutcomeRows,
            execution.MaxRowsPerBookkeepingTransaction,
            GroupsRead: page.Groups.Count,
            SourceRowsLoaded: page.Groups.Sum(group => group.Rows.Count),
            GroupsRecomputed: page.Groups.Count,
            Held: execution.Held,
            Postponed: execution.Postponed);
    }

    /// <summary>One row (or one group, through its first dirty row) with its plan and the rows its outcome is recorded on.</summary>
    private sealed record WorkItem(DirtyRow Row, ReplicationPlan Plan, IReadOnlyList<DirtyRow> StateRows);

    private sealed record ItemOutcome(
        WorkItem Item,
        bool Succeeded,
        string? Stamp,
        string? Error,
        ReplicationFault Fault,
        bool RemoteAttempted,
        ReplicationSendTally Tally);

    private sealed record BatchExecution(
        int Upserted,
        int Deleted,
        int Excluded,
        int Failed,
        int NoOpRows,
        int RemoteAttemptedRows,
        int RemoteFailedRows,
        int MaxObservedInFlightRows,
        double RequestCharge,
        int ThrottledRequests,
        TimeSpan RetryAfter,
        TimeSpan RemoteTime,
        TimeSpan BookkeepingTime,
        int BookkeepingTransactions,
        int BookkeepingOutcomeRows,
        int MaxRowsPerBookkeepingTransaction,
        int Held,
        int Postponed);

    private sealed class InFlightTracker
    {
        private int current;
        private int maximum;

        public int Maximum => Volatile.Read(ref maximum);

        public void Enter()
        {
            var observed = Interlocked.Increment(ref current);
            var previous = Volatile.Read(ref maximum);
            while (observed > previous)
            {
                var replaced = Interlocked.CompareExchange(ref maximum, observed, previous);
                if (replaced == previous)
                    break;
                previous = replaced;
            }
        }

        public void Exit() => Interlocked.Decrement(ref current);
    }

    private async Task<BatchExecution> ExecuteWetBatchAsync(
        IReadOnlyList<WorkItem> work,
        SnapshotReplicatorOptions options,
        Func<bool>? timeUp,
        CancellationToken cancellationToken)
    {
        int upserted = 0, deleted = 0, excluded = 0, failed = 0, noOpRows = 0, held = 0, postponed = 0;
        int remoteAttempted = 0, remoteFailed = 0, throttled = 0;
        double requestCharge = 0;
        TimeSpan retryAfter = default, remoteTime = default, bookkeepingTime = default;

        // A held row takes no place in a wave: nothing is sent and nothing is recorded for it.
        var admissible = new List<WorkItem>(work.Count);
        foreach (var item in work)
        {
            if (item.Plan.Kind == ReplicationPlanKind.Hold)
                held += item.StateRows.Count;
            else
                admissible.Add(item);
        }

        var tracker = new InFlightTracker();
        var active = new List<Task<ItemOutcome>>(Math.Min(options.MaxInFlightRows, admissible.Count));
        var next = 0;
        var bookkeepingTransactions = 0;
        var bookkeepingOutcomeRows = 0;
        var maxRowsPerBookkeepingTransaction = 0;
        var sendContext = new ReplicationSendContext(options.Table, options.OwnershipGuard);

        using var workerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var workerToken = workerCts.Token;

        void AdmitOne()
        {
            workerToken.ThrowIfCancellationRequested();
            ReplicationSendContext.EnsureOwnership(options.OwnershipGuard);
            active.Add(ExecuteItemAsync(admissible[next++], options.Destination, sendContext, tracker, workerToken));
        }

        try
        {
            while (next < admissible.Count)
            {
                // Admit one bounded wave, then wait until every outcome in that wave is
                // terminal before committing it as one set. No replacement is admitted
                // until the owner has committed (or rolled back) the complete wave, so the
                // number of remote-success/local-dirty rows is never above the active degree.
                while (next < admissible.Count && active.Count < options.MaxInFlightRows)
                {
                    if (timeUp is not null && timeUp())
                        break;
                    AdmitOne();
                }

                // The time limit came before this wave admitted anything.
                if (active.Count == 0)
                    break;

                var outcomes = new List<ItemOutcome>(active.Count);
                while (active.Count > 0)
                {
                    var completed = await Task.WhenAny(active);
                    active.Remove(completed);
                    outcomes.Add(await completed);
                }

                var stateOutcomes = outcomes.SelectMany(outcome =>
                    outcome.Item.StateRows.Select(row =>
                        outcome.Succeeded
                            ? ReplicationStateOutcome.Replicated(
                                row.PrimaryKey,
                                row.CapturedLastModified,
                                outcome.Stamp)
                            : ReplicationStateOutcome.Failed(
                                row.PrimaryKey,
                                row.CapturedLastModified,
                                outcome.Error!,
                                outcome.Fault)))
                    .ToList();
                var commitStarted = Stopwatch.GetTimestamp();
                store.CommitReplicationOutcomes(options.Table, stateOutcomes, EnsureCommitAllowed);
                bookkeepingTime += Stopwatch.GetElapsedTime(commitStarted);
                bookkeepingTransactions++;
                bookkeepingOutcomeRows += stateOutcomes.Count;
                maxRowsPerBookkeepingTransaction = Math.Max(
                    maxRowsPerBookkeepingTransaction,
                    stateOutcomes.Count);

                foreach (var outcome in outcomes)
                {
                    var rows = outcome.Item.StateRows.Count;
                    if (outcome.Succeeded)
                    {
                        if (outcome.Item.Plan.Excluded)
                            excluded += rows;
                        if (!outcome.RemoteAttempted)
                            noOpRows += rows;
                    }
                    else
                    {
                        failed += rows;
                    }

                    upserted += outcome.Tally.Writes;
                    deleted += outcome.Tally.Deletes;
                    requestCharge += outcome.Tally.RequestCharge;
                    throttled += outcome.Tally.ThrottledRequests;
                    retryAfter += outcome.Tally.RetryAfter;
                    remoteTime += outcome.Tally.RemoteTime;
                    if (outcome.RemoteAttempted)
                    {
                        remoteAttempted++;
                        if (!outcome.Succeeded)
                            remoteFailed++;
                    }
                }
            }

            for (var index = next; index < admissible.Count; index++)
                postponed += admissible[index].StateRows.Count;

            cancellationToken.ThrowIfCancellationRequested();
        }
        catch
        {
            // Stop admission and propagate the linked token into every in-flight remote call.
            // Observe all tasks before returning so no worker survives its gate owner.
            workerCts.Cancel();
            try
            {
                await Task.WhenAll(active);
            }
            catch
            {
                // The original cancellation/store exception is the useful one.
            }

            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }

        return new BatchExecution(
            upserted,
            deleted,
            excluded,
            failed,
            noOpRows,
            remoteAttempted,
            remoteFailed,
            tracker.Maximum,
            requestCharge,
            throttled,
            retryAfter,
            remoteTime,
            bookkeepingTime,
            bookkeepingTransactions,
            bookkeepingOutcomeRows,
            maxRowsPerBookkeepingTransaction,
            held,
            postponed);

        void EnsureCommitAllowed()
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReplicationSendContext.EnsureOwnership(options.OwnershipGuard);
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    private static async Task<ItemOutcome> ExecuteItemAsync(
        WorkItem item,
        IReplicationDestination destination,
        ReplicationSendContext context,
        InFlightTracker tracker,
        CancellationToken cancellationToken)
    {
        var plan = item.Plan;
        if (plan.Kind == ReplicationPlanKind.Fail)
            return new ItemOutcome(item, Succeeded: false, Stamp: null, plan.Reason, plan.Fault, RemoteAttempted: false, default);
        if (plan.Kind == ReplicationPlanKind.Done)
            return new ItemOutcome(item, Succeeded: true, plan.Stamp, Error: null, ReplicationFault.Row, RemoteAttempted: false, default);

        tracker.Enter();
        try
        {
            var result = await destination.SendAsync(item.Row, plan, context, cancellationToken);
            return result.Succeeded
                ? new ItemOutcome(item, Succeeded: true, result.Stamp, Error: null, ReplicationFault.Row, result.RemoteAttempted, result.Tally)
                : new ItemOutcome(item, Succeeded: false, Stamp: null, result.Error, result.Fault, result.RemoteAttempted, result.Tally);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Cancellation/gate loss is not a row failure and never touches the ledger.
            throw;
        }
        catch (ReplicationOwnershipLostException)
        {
            // Ownership is a batch-wide safety boundary, never per-row poison.
            throw;
        }
        catch (Exception exception)
        {
            // A destination that throws instead of returning a failure. Counted as the row's fault
            // and as having reached the service, so a destination that throws for every row still
            // stops the drain as a systemic failure.
            return new ItemOutcome(item, Succeeded: false, Stamp: null, ErrorText(exception), ReplicationFault.Row, RemoteAttempted: true, default);
        }
        finally
        {
            tracker.Exit();
        }
    }

    /// <summary>
    /// The dry-run path: pages the ENTIRE dirty set (nothing gets stamped, so a limit-only
    /// read would return the same rows forever) and emits every intended op to
    /// <c>meta.ReconOps</c> under one run id.
    /// </summary>
    private async Task<ReplicationRunResult> ExecuteDryRunAsync(
        string runId, SnapshotReplicatorOptions options, CancellationToken cancellationToken)
    {
        if (options.PruneReconOps)
            store.PruneReconOps(options.Table);

        int rowsRead = 0, upserted = 0, deleted = 0, excluded = 0, failed = 0, held = 0;
        string? cursor = null;
        var context = new ReplicationPlanContext(options.Table, dryRun: true);

        while (true)
        {
            var batch = ReadDirty(options, cursor, options.BatchSize);
            if (batch.Count == 0)
                break;

            var plans = await PlanAsync(options.Destination, batch, context, cancellationToken);
            for (var index = 0; index < batch.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var plan = plans[index];
                EmitReconOps(runId, options, batch[index], plan);
                upserted += plan.Writes.Count;
                deleted += plan.Deletes.Count;
                if (plan.Excluded) excluded++;
                if (plan.Kind == ReplicationPlanKind.Fail) failed++;
                if (plan.Kind == ReplicationPlanKind.Hold) held++;
            }

            rowsRead += batch.Count;
            cursor = batch[^1].PrimaryKey;

            if (batch.Count < options.BatchSize)
                break;
        }

        return new ReplicationRunResult(
            runId, DryRun: true, rowsRead, upserted, deleted, excluded, failed, HasMore: false, Held: held);
    }

    private async Task<ReplicationRunResult> ExecuteGroupedDryRunAsync(
        string runId,
        SnapshotReplicatorOptions options,
        IGroupedReplicationDestination grouped,
        CancellationToken cancellationToken)
    {
        if (options.PruneReconOps)
            store.PruneReconOps(options.Table);

        int dirtyRowsRead = 0, groupsRead = 0, sourceRowsLoaded = 0;
        int upserted = 0, deleted = 0, excluded = 0, failed = 0, held = 0;
        string? cursor = null;
        var context = new ReplicationPlanContext(options.Table, dryRun: true);
        while (true)
        {
            var page = store.ReadReplicationGroups(
                options.Table,
                grouped.Grouping!,
                cursor,
                options.BatchSize,
                dirtyGroupsOnly: true);
            if (page.Groups.Count == 0)
                break;

            var plans = await PlanGroupsAsync(grouped, page.Groups, context, cancellationToken);
            for (var index = 0; index < page.Groups.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var group = page.Groups[index];
                var plan = plans[index];
                var dirtyRows = group.DirtyRows;
                EmitReconOps(runId, options, dirtyRows[0], plan);
                dirtyRowsRead += dirtyRows.Count;
                sourceRowsLoaded += group.Rows.Count;
                groupsRead++;
                upserted += plan.Writes.Count;
                deleted += plan.Deletes.Count;
                if (plan.Excluded)
                    excluded += dirtyRows.Count;
                if (plan.Kind == ReplicationPlanKind.Fail)
                    failed += dirtyRows.Count;
                if (plan.Kind == ReplicationPlanKind.Hold)
                    held += dirtyRows.Count;
            }

            cursor = page.LastGroupKey;
            if (!page.HasMore)
                break;
        }

        return new ReplicationRunResult(
            runId,
            DryRun: true,
            RowsRead: dirtyRowsRead,
            upserted,
            deleted,
            excluded,
            failed,
            HasMore: false,
            GroupsRead: groupsRead,
            SourceRowsLoaded: sourceRowsLoaded,
            GroupsRecomputed: groupsRead,
            Held: held);
    }

    /// <summary>
    /// Writes one row's intended operations to <c>meta.ReconOps</c>: deletes first, then writes, then
    /// the excluded marker. A Send plan without intents, and Hold and Fail plans, are listed under the
    /// destination's name, so the dry run shows every row that would not settle quietly.
    /// </summary>
    private void EmitReconOps(string runId, SnapshotReplicatorOptions options, DirtyRow row, ReplicationPlan plan)
    {
        var emittedAt = DateTime.UtcNow;
        var table = options.Table.Name;

        foreach (var intent in plan.Deletes)
            Append(intent.Target, intent.Operation, intent.Id, intent.Route, intent.Hash);

        foreach (var intent in plan.Writes)
            Append(intent.Target, intent.Operation, intent.Id, intent.Route, intent.Hash);

        if (plan.Kind == ReplicationPlanKind.Send && plan.Deletes.Count == 0 && plan.Writes.Count == 0)
            Append(options.Destination.Name, "Send", null, null, null);

        if (plan.Excluded)
            Append("(none)", "Excluded", null, null, null);

        if (plan.Kind is ReplicationPlanKind.Hold or ReplicationPlanKind.Fail)
            Append(options.Destination.Name, plan.Kind.ToString(), null, null, null);

        void Append(string target, string operation, string? id, string? route, string? hash) =>
            store.AppendReconOp(new ReplicationReconOperation(
                runId,
                table,
                target,
                row.PrimaryKey,
                operation,
                id,
                route,
                hash,
                row.CapturedLastModified,
                emittedAt));
    }

    private IReadOnlyList<DirtyRow> ReadDirty(SnapshotReplicatorOptions options, string? afterPrimaryKey, int limit) =>
        options.Scopes is null
            ? store.ReadDirtyRows(options.Table, afterPrimaryKey, limit)
            : store.ReadDirtyRows(options.Table, afterPrimaryKey, limit, options.Scopes);

    private static async Task<IReadOnlyList<ReplicationPlan>> PlanAsync(
        IReplicationDestination destination,
        IReadOnlyList<DirtyRow> rows,
        ReplicationPlanContext context,
        CancellationToken cancellationToken)
    {
        if (rows.Count == 0)
            return [];

        return CheckPlans(destination, await destination.PlanAsync(rows, context, cancellationToken), rows.Count);
    }

    /// <summary>
    /// Plans a batch to send. When the destination throws for the batch, it plans again one row at a
    /// time, so one bad row cannot stop the same batch in every cycle:
    /// <list type="bullet">
    /// <item>If some rows plan and others throw, each row that throws is that row's own failure: it uses
    /// an attempt, and the row is parked after the limit.</item>
    /// <item>If every row throws on its own too, the destination itself is failing: no row is charged,
    /// and the first exception goes on to the caller inside a
    /// <see cref="ReplicationDestinationFailedException"/>.</item>
    /// <item>A batch of one row cannot tell the two apart: its error is recorded without using an
    /// attempt. Once the row shares a batch with rows that plan, it is charged like any bad row.</item>
    /// </list>
    /// The Cosmos destination never throws here: it turns a row it cannot map into a failure itself.
    /// </summary>
    private static async Task<IReadOnlyList<ReplicationPlan>> PlanWetAsync(
        IReplicationDestination destination,
        IReadOnlyList<DirtyRow> rows,
        ReplicationPlanContext context,
        CancellationToken cancellationToken)
    {
        try
        {
            return await PlanAsync(destination, rows, context, cancellationToken);
        }
        catch (Exception exception) when (rows.Count == 1 && IsDestinationFailure(exception, cancellationToken))
        {
            return
            [
                ReplicationPlan.Fail(
                    $"{destination.Name} could not plan row '{rows[0].PrimaryKey}': {ErrorText(exception)}",
                    ReplicationFault.Service),
            ];
        }
        catch (Exception exception) when (rows.Count > 1 && IsDestinationFailure(exception, cancellationToken))
        {
            var plans = new List<ReplicationPlan>(rows.Count);
            var failed = 0;
            foreach (var row in rows)
            {
                try
                {
                    plans.Add((await PlanAsync(destination, [row], context, cancellationToken))[0]);
                }
                catch (Exception rowException) when (IsDestinationFailure(rowException, cancellationToken))
                {
                    failed++;
                    plans.Add(ReplicationPlan.Fail(
                        $"{destination.Name} could not plan row '{row.PrimaryKey}': {ErrorText(rowException)}"));
                }
            }

            if (failed == rows.Count)
                throw new ReplicationDestinationFailedException(destination.Name, exception);

            return plans;
        }
    }

    /// <summary>An exception the destination's own code threw, as opposed to cancellation or a lost gate.</summary>
    private static bool IsDestinationFailure(Exception exception, CancellationToken cancellationToken) =>
        exception is not ReplicationOwnershipLostException
        && !(exception is OperationCanceledException && cancellationToken.IsCancellationRequested);

    /// <summary>The ledger needs a non-empty error: an exception with a blank message is named by its type.</summary>
    internal static string ErrorText(Exception exception) =>
        string.IsNullOrWhiteSpace(exception.Message) ? exception.GetType().FullName ?? "Exception" : exception.Message;

    private static async Task<IReadOnlyList<ReplicationPlan>> PlanGroupsAsync(
        IGroupedReplicationDestination destination,
        IReadOnlyList<ReplicationGroup> groups,
        ReplicationPlanContext context,
        CancellationToken cancellationToken)
    {
        if (groups.Count == 0)
            return [];

        return CheckPlans(destination, await destination.PlanGroupsAsync(groups, context, cancellationToken), groups.Count);
    }

    private static IReadOnlyList<ReplicationPlan> CheckPlans(
        IReplicationDestination destination,
        IReadOnlyList<ReplicationPlan>? plans,
        int expected)
    {
        if (plans is null || plans.Count != expected || plans.Any(plan => plan is null))
        {
            throw new InvalidOperationException(
                $"Destination '{destination.Name}' must return exactly one plan per row: " +
                $"it returned {plans?.Count ?? 0} for {expected}.");
        }

        return plans;
    }

    private static IGroupedReplicationDestination? Grouped(IReplicationDestination destination) =>
        destination is IGroupedReplicationDestination { Grouping: not null } grouped ? grouped : null;

    private static Func<bool>? TimeLimitCheck(SnapshotReplicatorOptions options)
    {
        if (options.TimeLimit is not { } limit)
            return null;

        var clock = options.TimeProvider;
        var started = clock.GetTimestamp();
        return () => clock.GetElapsedTime(started) >= limit;
    }

    private static void ValidateOptions(SnapshotReplicatorOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Table);
        ArgumentNullException.ThrowIfNull(options.Destination);
        ArgumentNullException.ThrowIfNull(options.TimeProvider);

        if (options.BatchSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(options.BatchSize), "Batch size must be positive.");
        if (options.MaxInFlightRows <= 0)
            throw new ArgumentOutOfRangeException(nameof(options.MaxInFlightRows), "Max in-flight rows must be positive.");
        if (options.TimeLimit is { } limit && limit <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options.TimeLimit), "The time limit must be positive when set.");
        if (options.Scopes is not null && Grouped(options.Destination) is not null)
        {
            throw new ArgumentException(
                $"Destination '{options.Destination.Name}' reads whole groups, which may span scopes, " +
                "so it cannot take a scope filter.",
                nameof(options));
        }
    }
}

/// <summary>
/// A destination that sends groups of rows as one unit (many rows to one Cosmos document). The pump
/// reads such a table group by group; each group's plan is recorded on all of its dirty rows.
/// Internal: only the built-in Cosmos destination groups.
/// </summary>
internal interface IGroupedReplicationDestination : IReplicationDestination
{
    /// <summary>Non-null when this destination reads groups instead of rows.</summary>
    CosmosGroupProjection? Grouping { get; }

    ValueTask<IReadOnlyList<ReplicationPlan>> PlanGroupsAsync(
        IReadOnlyList<ReplicationGroup> groups,
        ReplicationPlanContext context,
        CancellationToken cancellationToken);
}
