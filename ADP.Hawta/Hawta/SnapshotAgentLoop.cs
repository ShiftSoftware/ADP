using Microsoft.Azure.Cosmos;

namespace ShiftSoftware.ADP.Hawta;

public sealed class SnapshotAgentOptions
{
    public required SourceRegistry Registry { get; init; }

    /// <summary>The write DB path — instance-local disk, never a network share.</summary>
    public required string WriteDatabasePath { get; init; }

    /// <summary>
    /// Where DuckDB caches downloaded extensions. Null keeps DuckDB's own default, which is
    /// right for dev. Point it at persistent storage on any host whose default is ephemeral —
    /// see <see cref="SnapshotStoreOptions.ExtensionDirectory"/> for why that matters.
    /// </summary>
    public string? ExtensionDirectory { get; init; }

    /// <summary>
    /// Read-only directories holding extensions that shipped with the deployment. Set this and the
    /// agent never fetches an extension at runtime.
    /// See <see cref="SnapshotStoreOptions.ExtensionDirectories"/> for the required layout.
    /// </summary>
    public IReadOnlyList<string>? ExtensionDirectories { get; init; }

    /// <summary>
    /// Azure Storage connection string for DuckDB's own <c>az://</c> access, when
    /// <see cref="PublishStore"/> is a container. Set it from the same configuration value as the
    /// store's — the two halves authenticate independently and configuring only one fails at the
    /// first export, not at startup.
    /// </summary>
    public string? AzureConnectionString { get; init; }

    /// <summary>
    /// Runs against every write-DB connection the loop opens, before the schema bootstrap — where a
    /// host registers the DuckDB scalar functions its projection sources call. See
    /// <see cref="SnapshotStoreOptions.ConfigureConnection"/>.
    /// </summary>
    public Action<DuckDB.NET.Data.DuckDBConnection>? ConfigureStoreConnection { get; init; }

    /// <summary>The read tier's location (local folder in dev, the blob container in prod).</summary>
    public required string PublishDirectory { get; init; }

    /// <summary>
    /// Where the publish tier reads and writes. Null means a plain local directory at
    /// <see cref="PublishDirectory"/> — the incumbent behaviour. Set it to a
    /// <see cref="BlobPublishStore"/> to publish into a container.
    ///
    /// <para>One store serves the whole cycle: the publisher, the in-process retention sweep and
    /// the cold-start rebuild all take THIS instance. They must never resolve their own, or a
    /// deployment could end up publishing to one location and rebuilding from another — which
    /// presents as an empty estate after a swap, not as a configuration error.</para>
    /// </summary>
    public PublishStore? PublishStore { get; init; }

    public required string SnapshotName { get; init; }

    /// <summary>
    /// Minimum interval between publishes, except after a change in a source with
    /// <see cref="SnapshotSource.PublishWhenChanged"/>. The publisher itself skips unchanged sets.
    /// </summary>
    public TimeSpan PublishCadence { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Dark-launch mode: ingest + publish only — the pump does not run at all, for any destination.
    /// (Dry-run PUMPS are an on-demand recon operation via
    /// <see cref="CosmosSnapshotReplicatorOptions.DryRun"/>, not something the loop repeats
    /// every cycle: nothing gets stamped, so each cycle would re-plan the entire dirty set.)
    /// </summary>
    public bool DryRun { get; init; }

    /// <summary>
    /// Null = ungated: nothing serialises two agent instances writing the same estate. Safe
    /// only for a deployment that provably runs one process. Any multi-instance deployment —
    /// including slot swaps, whose old and new instances overlap — must configure a gate.
    /// </summary>
    public SnapshotWriteGateOptions? WriteGate { get; init; }

    /// <summary>
    /// The process keeps the write gate from its first cycle until <see cref="SnapshotAgentLoop.RunAsync"/> ends, and
    /// another process waits until then. The marker still says whether a cycle runs: active at its start, clean at its
    /// end. So a process that is stopped between two cycles leaves a clean marker, and the next one begins at once.
    /// <see cref="SnapshotAgentLoop.RunAsync"/> then also cleans up the main published set every
    /// <see cref="CleanupCadence"/>, because no other job can take the gate any more.
    ///
    /// <para>Off by default: every cycle takes the gate and hands it back. Needs a <see cref="WriteGate"/> with
    /// <see cref="SnapshotWriteGateOptions.TakeOverAfter"/>, because a process that ends inside a cycle leaves the marker
    /// active. <see cref="SnapshotAgentLoop.RunCycleAsync"/> and <see cref="SnapshotAgentLoop.RunSourceOnceAsync"/> do
    /// not use it.</para>
    ///
    /// <para>When the gate is lost, the reads between cycles are thrown away. When it is held again and another holder
    /// worked in between, the loop deletes its write database and begins again from the published set, because the
    /// other holder's rows are newer.</para>
    /// </summary>
    public bool KeepGate { get; init; }

    /// <summary>With <see cref="KeepGate"/>: how often the loop cleans up the main published set (<see cref="SnapshotRetention"/>).</summary>
    public TimeSpan CleanupCadence { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>With <see cref="KeepGate"/>: what the cleanup keeps by age. See <see cref="SnapshotRetentionOptions.MinimumAge"/>.</summary>
    public TimeSpan CleanupMinimumAge { get; init; } = TimeSpan.FromMinutes(45);

    /// <summary>How long a read between cycles may take in all (<see cref="SnapshotSource.ReadBetweenCycles"/>). Then it is cancelled and recorded as failed.</summary>
    internal TimeSpan ReadTimeLimit { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>How long a stop waits for the reads between cycles after it cancelled them.</summary>
    internal TimeSpan ReadStopWait { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Per-table parquet export sort, passed through to the publisher.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>>? SortColumns { get; init; }

    /// <summary>Published sets kept by retention — a recovery window, not a storage knob. See <see cref="SnapshotPublishOptions.KeepPublishes"/>.</summary>
    public int KeepPublishes { get; init; } = 3;

    /// <summary>
    /// Further published sets, each carrying some of the tables in a place of its own, for readers that must
    /// not be given the whole estate. Empty by default. See <see cref="SnapshotScopedPublish"/>.
    /// </summary>
    public IReadOnlyList<SnapshotScopedPublish> ScopedPublishes { get; init; } = [];

    /// <summary>
    /// Drain bound: pump batches per table per cycle (a stuck-failing batch dead-letters after 5 attempts anyway).
    /// A table can also bound its pump by time, with <see cref="SnapshotSource.ReplicationTimeLimit"/>.
    /// </summary>
    public int MaxPumpBatchesPerCycle { get; init; } = 100;

    /// <summary>
    /// Concurrent FETCHES per cycle, for sources that declare <see cref="SnapshotSource.Fetch"/>.
    /// The merge drain is serial and in registry order at every degree.
    ///
    /// <para><b>1 — the default — is exactly today's behaviour</b>, so adopting this package
    /// changes nothing until a host opts in, and setting the host's knob back to 1 is the kill
    /// switch: production drops to serial fetching with a config change and no redeploy. 1 also
    /// switches <see cref="SnapshotSource.ReadBetweenCycles"/> off.</para>
    ///
    /// <para>Reads between cycles share it with the cycle's own fetches: a cycle gets what they leave,
    /// and at least 1. The same holds for <see cref="IngestMaxBufferedRows"/> and
    /// <see cref="IngestMaxPerConcurrencyGroup"/>.</para>
    /// </summary>
    public int IngestDegree { get; init; } = 1;

    /// <summary>Fetched-but-unmerged rows above which admission stops. See <see cref="SnapshotIngestDispatcherOptions.MaxBufferedRows"/>.</summary>
    public int IngestMaxBufferedRows { get; init; } = 100_000;

    /// <summary>Concurrent fetches per <see cref="SnapshotSource.ConcurrencyGroup"/> — the per-remote-box cap.</summary>
    public int IngestMaxPerConcurrencyGroup { get; init; } = 2;

    /// <summary>Injectable clock for tests.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>Upper bound on idle sleep between scheduler checks.</summary>
    public TimeSpan MaxIdleWait { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How long to back off when the gate is held elsewhere or a cycle crashed at store level.</summary>
    public TimeSpan GateRetryWait { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Observability callback (the host adapts to its logger). Exceptions in the callback are swallowed.</summary>
    public Action<SnapshotAgentEvent>? OnEvent { get; init; }

    /// <summary>
    /// The run-log exporter. Null keeps it off, the incumbent behaviour. When set, the loop copies
    /// the run tables (<c>meta.SyncRuns</c>, <c>meta.PublishRuns</c>, <c>meta.CycleRuns</c>,
    /// <c>meta.PumpRuns</c>, <c>meta.FetchRuns</c>) to parquet on <see cref="SnapshotRunLogOptions.Cadence"/>, once more
    /// at shutdown, and never per cycle. Facts only, into a location of its own, never into the
    /// published set. A flush that fails is a warning, never a failed cycle. Once a day, after a
    /// cadence flush, the loop also prunes flushed rows of earlier days out of the write DB
    /// (<see cref="SnapshotRunLog.Prune"/>); with the run log off nothing is ever pruned, because
    /// nothing was ever copied out. See <see cref="SnapshotRunLog"/>.
    /// </summary>
    public SnapshotRunLogOptions? RunLog { get; init; }

    /// <summary>
    /// What the pump writes through instead of a Cosmos client: an in-memory container for the
    /// engine's own tests and for the host repository's drills, which need a wet cycle with no
    /// Cosmos anywhere. Null in production, where the client given to the loop is the transport.
    /// </summary>
    internal ICosmosSnapshotTransport? ReplicationTransport { get; init; }
}

public enum SnapshotAgentEventLevel { Info, Warning, Error }

public sealed record SnapshotAgentEvent(
    SnapshotAgentEventLevel Level,
    string Message,
    string? SourceKey = null,
    Exception? Exception = null);

/// <summary>One ingest attempt within a cycle.</summary>
public sealed record SnapshotAgentSourceRun(string SourceKey, SnapshotMergeResult? Merge, Exception? Error);

/// <summary>One table's pump drain within a cycle (accumulated across batches).</summary>
/// <param name="StopReason">Why the drain stopped, as <see cref="ReplicationDrainStop"/> names it. Null when the caller did not record one.</param>
/// <param name="StartedAt">System-clock UTC time the drain started. Default when the caller did not record one.</param>
/// <param name="FinishedAt">System-clock UTC time the drain finished. Default when the caller did not record one.</param>
/// <param name="Held">Rows the destination left queued this cycle.</param>
/// <param name="Postponed">Rows read but not started because the table's time limit was reached.</param>
public sealed record SnapshotAgentPumpRun(
    string Table,
    int Batches,
    int RowsRead,
    int Upserted,
    int Deleted,
    int Excluded,
    int Failed,
    bool Drained,
    int RemoteAttemptedRows = 0,
    int RemoteFailedRows = 0,
    int MaxObservedInFlightRows = 0,
    double RequestCharge = 0,
    int ThrottledRequests = 0,
    TimeSpan CosmosOperationTime = default,
    TimeSpan BookkeepingTime = default,
    int GroupsRead = 0,
    int SourceRowsLoaded = 0,
    int GroupsRecomputed = 0,
    int DeadLettered = 0,
    string? StopReason = null,
    DateTime StartedAt = default,
    DateTime FinishedAt = default,
    int Held = 0,
    int Postponed = 0);

/// <summary>What one cycle did.</summary>
public sealed record SnapshotAgentCycle(
    bool GateAcquired,
    bool ColdStartRebuild,
    IReadOnlyList<SnapshotAgentSourceRun> Sources,
    IReadOnlyList<SnapshotAgentPumpRun> Pumps,
    SnapshotPublishResult? Publish)
{
    public static readonly SnapshotAgentCycle Idle = new(true, false, [], [], null);
    public static readonly SnapshotAgentCycle GateUnavailable = new(false, false, [], [], null);

    /// <summary>The id of this cycle's row in <c>meta.CycleRuns</c>. Null for an idle cycle, which records nothing.</summary>
    public string? CycleId { get; init; }

    /// <summary>
    /// What the run log did at the end of this cycle. Null when no flush was due, when the run log
    /// is off, and when the flush failed (that is reported as a warning event instead).
    /// </summary>
    public SnapshotRunLogFlushResult? RunLog { get; init; }

    /// <summary>
    /// The scoped publishes this cycle ran, in configured order. One that had nothing to do is not listed:
    /// its store was not touched.
    /// </summary>
    public IReadOnlyList<SnapshotAgentScopedPublishRun> ScopedPublishes { get; init; } = [];
}

/// <summary>
/// The dispatcher: per-source cadences, each cycle bracketed by the write gate. A cycle is:
/// gate → cold-start rebuild if the write DB is fresh → ingest every due source → pump the
/// affected tables (wet mode) → publish on its own cadence → release.
///
/// <para><b>One sequential worker for everything that touches the store</b> — it is
/// single-connection and single-writer, and merges are ≤ 60 ms outside one 8.2 s outlier, so
/// there is nothing there worth parallelising. What IS worth parallelising is the wait in front
/// of it: fetch is 95.4–97.9 % of a cycle. Sources that declare
/// <see cref="SnapshotSource.Fetch"/> have that half dispatched ahead by
/// <see cref="SnapshotIngestDispatcher"/>, bounded by <see cref="SnapshotAgentOptions.IngestDegree"/>
/// and by rows in flight; the merge drain stays serial and in registry order, and every run
/// record, source stamp and piece of scheduler state is still written by it.</para>
/// Not thread-safe by contract: one loop instance, one caller at a time
/// (<see cref="RunAsync"/> is the caller in production; <see cref="RunSourceOnceAsync"/>
/// is for admin force-runs while the loop is NOT running the same instance).
/// </summary>
public sealed class SnapshotAgentLoop : IDisposable
{
    private readonly SnapshotAgentOptions options;
    private readonly CosmosClient? cosmosClient;
    private readonly Dictionary<string, DateTimeOffset> nextDue = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset nextPublish = DateTimeOffset.MinValue;

    // The run log's state. The boot time comes from the SYSTEM clock, not the TimeProvider: the
    // run tables are stamped with DateTime.UtcNow, and the "since boot" filter has to speak the
    // same clock. The first flush is due at once, so the first cycle after a boot leaves a trace;
    // after that the cadence applies. Cadence arithmetic uses the TimeProvider like the rest.
    private DateTime bootStartedAt = DateTime.UtcNow;
    private string bootId;
    private DateTimeOffset nextRunLogFlush = DateTimeOffset.MinValue;
    private DateTime? runLogFlushedThrough;
    private DateOnly? runLogPrunedOn;
    private long cycleSequence;

    // The gate's last holder of this loop. A marker with another id means that someone else worked since.
    private string? lastHolderId;
    // Another process worked last, so the write database is out of date. Stays set until it is deleted.
    private bool startOver;
    // The holder whose silent end this loop waits out, so the wait is reported once and not at every look.
    private string? waitingOutHolder;

    // Set only while RunAsync runs. With KeepGate it holds the gate between cycles.
    private bool endless;
    private WriteGateLease? keptGate;
    // With KeepGate: whether this loop said that another process holds the gate, so it says so once per wait.
    private bool saidGateIsHeld;
    private DateTimeOffset nextCleanup = DateTimeOffset.MinValue;

    // The reads of sources with ReadBetweenCycles. Null when no source has the option, or IngestDegree is 1.
    private readonly SnapshotReadsBetweenCycles? reads;
    // Whether a cycle ran to its end since the start, or since the loop began again. Until then every read is part
    // of a cycle, so the first publish is complete.
    private bool firstCycleRan;

    private SnapshotStore? store;
    private SnapshotReplicator? pump;

    // The Cosmos transport and the per-table Cosmos destinations, made when the store opens. A
    // table that sets a Destination brings its own.
    private ICosmosSnapshotTransport? cosmosTransport;
    private readonly Dictionary<string, IReplicationDestination> cosmosDestinations = new(StringComparer.OrdinalIgnoreCase);

    // The scoped publishes whose store is known to match the write database: each published, or found nothing to
    // publish, since its tables last changed. Empty at every start, so each runs once per process at least.
    private readonly HashSet<string> scopedPublishesCurrent = new(StringComparer.OrdinalIgnoreCase);

    public SnapshotAgentLoop(SnapshotAgentOptions options, CosmosClient? cosmosClient)
    {
        if (options.MaxPumpBatchesPerCycle <= 0)
            throw new ArgumentOutOfRangeException(
                nameof(options.MaxPumpBatchesPerCycle),
                "Max pump batches per cycle must be positive.");

        options.RunLog?.Validate();
        ValidateScopedPublishes(options);

        if (options.KeepGate && options.WriteGate?.TakeOverAfter is null)
            throw new InvalidOperationException(
                "KeepGate needs a WriteGate with TakeOverAfter. A process that ends inside a cycle leaves the marker active, " +
                "and without TakeOverAfter Hawta would then stand still until a person resets the gate.");
        if (options.CleanupCadence <= TimeSpan.Zero || options.CleanupMinimumAge < TimeSpan.Zero
            || options.ReadTimeLimit <= TimeSpan.Zero || options.ReadStopWait < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options),
                "CleanupCadence and ReadTimeLimit must be positive, and CleanupMinimumAge cannot be negative.");

        var readers = options.Registry.Sources.Where(source => source is { Enabled: true, ReadBetweenCycles: true }).ToList();
        if (readers.Count > 0 && options.WriteGate is not null && !options.KeepGate)
            throw new InvalidOperationException(
                $"Source(s) {string.Join(", ", readers.Select(source => $"'{source.Key}'"))} read between cycles, which needs " +
                "KeepGate when the loop has a write gate. Otherwise another process could work while a read goes on, and the " +
                "read could then merge older rows over that process's newer ones.");

        this.options = options;
        this.cosmosClient = cosmosClient;
        bootId = SnapshotRunLog.NewBootId(bootStartedAt);
        if (readers.Count > 0 && options.IngestDegree > 1)
            reads = new SnapshotReadsBetweenCycles(options);

        if (!options.DryRun
            && cosmosClient is null
            && options.ReplicationTransport is null
            && options.Registry.Sources.Any(s => s is { Families.Count: > 0, ReplicationEnabled: true }))
        {
            throw new InvalidOperationException(
                "Wet mode with replicated tables requires a CosmosClient (set DryRun for dark-launch).");
        }

        // A Cosmos-READING source fails at STARTUP without a client, never per cadence tick, and
        // DryRun does not excuse it — DryRun darkens the pump, not the reads.
        //
        // Without this guard such a source has Families = null, so it slips past the check above:
        // the host starts clean, then throws on every tick, and its table publishes as well-formed
        // EMPTY parquet. A consumer cannot tell that from "this table genuinely has no rows", and
        // for a table whose absent rows mean "the dealer did not do it", the empty version is a
        // report that accuses everyone. Dark DMS dealers are allowed to ship dark because their
        // table has live siblings keeping it real; a Cosmos-only table has none.
        var cosmosReaders = options.Registry.Sources.Where(s => s.CosmosRead is not null).ToList();
        if (cosmosClient is null && cosmosReaders.Count > 0)
        {
            throw new InvalidOperationException(
                "Cosmos-reading source(s) require a CosmosClient: " +
                string.Join(", ", cosmosReaders.Select(s => $"'{s.Key}' ({s.CosmosRead})")) +
                ". A source that cannot reach its container must not be registered at all — turning it " +
                "off with Enabled still ensures, publishes and rebuilds an empty table.");
        }
    }

    /// <summary>The store, once a cycle has opened it (exposed for hosts' diagnostics endpoints).</summary>
    public SnapshotStore? Store => store;

    /// <summary>
    /// This process lifetime's id. It is the run log's file name, so a host that prints it in its
    /// startup line lets an operator match the log stream to the files. It changes when the loop begins
    /// again with a new write database, because another process worked in between; an event names the new one.
    /// </summary>
    public string BootId => bootId;

    /// <summary>When this boot id began, by the system clock: at construction, or when the loop began again. Run-log rows older than this belong to an earlier boot.</summary>
    public DateTime BootStartedAt => bootStartedAt;

    /// <summary>Runs cycles until cancelled. Contains its own failures: a crashed cycle is an event + backoff, not a dead agent.</summary>
    /// <summary>
    /// True once a cycle has completed <b>with the gate held</b> — meaning the write DB opened,
    /// any cold-start rebuild from the published set finished, and the estate is serviceable.
    ///
    /// <para>This is the signal a slot-swap warm-up needs (D3). Every swap hands a new instance an
    /// empty local disk, so the incoming instance must rebuild before it can publish; pinging an
    /// endpoint that reports merely "the process started" would complete the swap during exactly
    /// the window the warm-up exists to cover, which is worse than not warming at all.</para>
    ///
    /// <para>A cycle that could not take the gate does NOT count: it did no work and proves
    /// nothing about this instance's readiness.</para>
    /// </summary>
    public bool HasCompletedAServiceableCycle => Volatile.Read(ref serviceableCycles) > 0;

    private int serviceableCycles;

    /// <summary>How many passes of <see cref="RunAsync"/> have ended. For tests, which move a clock between passes.</summary>
    internal int PassesEnded => Volatile.Read(ref passesEnded);

    private int passesEnded;

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        endless = true;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var wait = options.GateRetryWait;
                var wakeForTheGateAndTheReads = true;
                try
                {
                    await LetGoOfALostGateAsync();
                    LookAfterTheReads();
                    var cycle = await RunDueWorkAsync(cancellationToken);
                    if (cycle.GateAcquired)
                    {
                        Interlocked.Increment(ref serviceableCycles);
                        wait = ComputeWait();
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception exception)
                {
                    Emit(SnapshotAgentEventLevel.Error, "Cycle failed at store level; backing off.", exception: exception);
                    wakeForTheGateAndTheReads = false;
                }

                Interlocked.Increment(ref passesEnded);
                if (!await WaitAsync(wait, wakeForTheGateAndTheReads, cancellationToken)) break;
            }
        }
        finally
        {
            // The gate first: a read writes nothing, so another process must not wait for the reads.
            await HandTheGateBackAsync();
            await StopTheReadsAsync();
            endless = false;
        }

        // The final flush, once the loop has stopped and before the host disposes it. No gate is
        // held and none is needed: run-log files are per boot. One attempt, no retry. A lost tail
        // is bounded by the cadence and is visible in the log itself, because the next boot's rows
        // start a new file.
        FlushRunLog("shutdown");
    }

    /// <summary>
    /// One scheduler cycle: due sources only. Returns without work (and without touching
    /// the gate) when nothing is due.
    /// </summary>
    public async Task<SnapshotAgentCycle> RunCycleAsync(CancellationToken cancellationToken)
    {
        var work = WhatIsDue();
        if (work.IsEmpty)
            return SnapshotAgentCycle.Idle;

        return await RunAsync(work, forced: false, cancellationToken);
    }

    /// <summary>
    /// The cycle of one pass of <see cref="RunAsync"/>. With <see cref="SnapshotAgentOptions.KeepGate"/> a loop that does
    /// not hold its gate runs a cycle also when nothing is due: only a cycle takes the gate, and the reads between cycles
    /// start only under it.
    /// </summary>
    private async Task<SnapshotAgentCycle> RunDueWorkAsync(CancellationToken cancellationToken)
    {
        var work = WhatIsDue();
        if (work.IsEmpty && !(KeepsGate && keptGate is null))
        {
            // A marker that could not be written clean after the last cycle is written again now, before the loop waits.
            if (keptGate is { MarkerIsClean: false } gate)
                await EndTheCycleAsync(gate);
            return SnapshotAgentCycle.Idle;
        }

        return await RunAsync(work, forced: false, cancellationToken);
    }

    /// <summary>What a cycle has to do: sources to merge, a publish, and with <see cref="SnapshotAgentOptions.KeepGate"/> a cleanup.</summary>
    private sealed record Work(IReadOnlyList<SnapshotSource> Sources, bool Publish, bool Cleanup)
    {
        public bool IsEmpty => Sources.Count == 0 && !Publish && !Cleanup;
    }

    /// <summary>
    /// The due work. A source that reads between cycles is due when a result of its read can be merged; its read
    /// itself starts outside, in <see cref="StartDueReads"/>.
    /// </summary>
    private Work WhatIsDue()
    {
        var now = options.TimeProvider.GetUtcNow();
        var readsGoOn = ReadsGoOn;
        return new Work(
            [.. options.Registry.Sources.Where(source => source.Enabled && (readsGoOn && source.ReadBetweenCycles
                ? reads!.HasEnded(source)
                : NextDueFor(source.Key) <= now))],
            nextPublish <= now,
            KeepsGate && nextCleanup <= now);
    }

    /// <summary>Whether this loop keeps the gate between cycles now: only in <see cref="RunAsync"/>.</summary>
    private bool KeepsGate => endless && options.KeepGate;

    /// <summary>Whether the reads of sources with <see cref="SnapshotSource.ReadBetweenCycles"/> go on between cycles now.</summary>
    private bool ReadsGoOn => endless && reads is not null && firstCycleRan;

    /// <summary>
    /// After the lease was lost: throws the reads away, because another process may work now, and gives the lease
    /// object up. The next cycle asks for the gate again.
    /// </summary>
    private async Task LetGoOfALostGateAsync()
    {
        if (keptGate is not { LostToken.IsCancellationRequested: true } gate)
            return;

        keptGate = null;
        var thrownAway = reads?.GiveUpAll(SnapshotFetchOutcome.ThrownAway) ?? [];
        RecordGivenUp(thrownAway);
        try
        {
            await gate.DisposeAsync();
        }
        catch
        {
            // The lease is gone already. The marker stays as it was: clean between cycles, active inside one.
        }

        Emit(SnapshotAgentEventLevel.Warning,
            $"The write gate was lost: its lease could not be renewed. {thrownAway.Count} read(s) between cycles are thrown " +
            "away. This process asks for the gate again, and begins again from the published set if another process " +
            "worked in between.");
    }

    /// <summary>At the stop: the marker is written clean, if a cycle left it otherwise, and the lease is released.</summary>
    private async Task HandTheGateBackAsync()
    {
        if (keptGate is not { } gate)
            return;

        keptGate = null;
        try
        {
            await gate.DisposeAsync();
        }
        catch (Exception exception)
        {
            Emit(SnapshotAgentEventLevel.Warning,
                "The write gate could not be handed back at the stop. The next process takes it over after its wait.",
                exception: exception);
        }
    }

    /// <summary>At the stop, after the gate: cancels the reads between cycles, and waits a little for them.</summary>
    private async Task StopTheReadsAsync()
    {
        if (reads is null)
            return;

        RecordGivenUp(reads.GiveUpAll(SnapshotFetchOutcome.Cancelled));
        await reads.WaitForTheThreadsAsync(options.ReadStopWait);
    }

    /// <summary>
    /// Before each pass: frees the places of cancelled reads that ended, cancels the reads that took too long (the
    /// next cycle records them as failed), names the cancelled ones that do not end, and starts the due reads.
    /// </summary>
    private void LookAfterTheReads()
    {
        if (reads is null)
            return;

        reads.Sweep();
        reads.CancelTheOverdue();
        foreach (var source in reads.StillRunningAfterCancel(TimeSpan.FromMinutes(5)))
        {
            Emit(SnapshotAgentEventLevel.Warning,
                "This read was cancelled more than 5 minutes ago and has not ended. It keeps its place in the limits until " +
                $"it ends{(source.ConcurrencyGroup is null ? "" : $": one of the {options.IngestMaxPerConcurrencyGroup} of group {source.ConcurrencyGroup}")}.",
                source.Key);
        }

        StartDueReads();
    }

    /// <summary>
    /// Starts the due reads between cycles that have a place, the one that has been due for the longest time first.
    /// Only while this process holds the gate: a read that started under another holder could merge older rows.
    /// </summary>
    private void StartDueReads()
    {
        if (!ReadsGoOn || (options.WriteGate is not null && keptGate is not { LostToken.IsCancellationRequested: false }))
            return;

        var now = options.TimeProvider.GetUtcNow();
        reads!.Start(options.Registry.Sources
            .Where(source => source is { Enabled: true, ReadBetweenCycles: true } && NextDueFor(source.Key) <= now)
            .OrderBy(source => NextDueFor(source.Key)));
    }

    /// <summary>Records reads that were given up in <c>meta.FetchRuns</c>. Their sources stay due.</summary>
    private void RecordGivenUp(IReadOnlyList<(SnapshotSource Source, SnapshotFetched Fetched)> givenUp)
    {
        if (store is null)
            return;

        foreach (var (source, fetched) in givenUp)
            SnapshotIngestDispatcher.RecordFetch(store, source, fetched, runId: null);
    }

    /// <summary>
    /// Writes the marker clean after a cycle and keeps the lease. A failed write is tried once more at once: a process
    /// that ends while the marker still says active leaves a silent end, and the next process waits to take over. After a
    /// second failure the loop tries again at its next pass, at most <see cref="SnapshotAgentOptions.MaxIdleWait"/> later.
    /// </summary>
    private async Task EndTheCycleAsync(WriteGateLease gate)
    {
        var failure = await gate.EndWorkAsync();
        if (failure is not null && !gate.LostToken.IsCancellationRequested)
            failure = await gate.EndWorkAsync();

        if (failure is not null && !gate.LostToken.IsCancellationRequested)
        {
            Emit(SnapshotAgentEventLevel.Warning,
                "The write gate's marker could not be written clean after the cycle, also not at a second try. " +
                "The loop tries again at its next pass.",
                exception: failure);
        }
    }

    /// <summary>
    /// The cleanup of the main published set that a separate job did before <see cref="SnapshotAgentOptions.KeepGate"/>:
    /// manifests beyond <see cref="SnapshotAgentOptions.KeepPublishes"/>, and files that no manifest names, once they are
    /// older than <see cref="SnapshotAgentOptions.CleanupMinimumAge"/>. Under the gate, which it asks before each delete.
    /// A failure is a warning; the next time is set before the attempt.
    /// </summary>
    private void CleanUp(Action? ownershipGuard)
    {
        nextCleanup = options.TimeProvider.GetUtcNow() + options.CleanupCadence;
        var publishStore = options.PublishStore ?? new LocalPublishStore(options.PublishDirectory);
        try
        {
            var result = SnapshotRetention.Sweep(new SnapshotRetentionOptions
            {
                PublishDirectory = options.PublishDirectory,
                Store = publishStore,
                SnapshotName = options.SnapshotName,
                KeepPublishes = options.KeepPublishes,
                MinimumAge = options.CleanupMinimumAge,
                TimeProvider = options.TimeProvider,
                Delete = path =>
                {
                    ownershipGuard?.Invoke();
                    return publishStore.Delete(path);
                },
            });

            if (result.ManifestsDeleted + result.ParquetFilesDeleted > 0)
            {
                Emit(SnapshotAgentEventLevel.Info,
                    $"Cleanup: deleted {result.ManifestsDeleted} manifest(s) and {result.ParquetFilesDeleted} parquet file(s).");
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not ReplicationOwnershipLostException)
        {
            Emit(SnapshotAgentEventLevel.Warning,
                $"Cleanup of the published set failed; it is tried again in {options.CleanupCadence.TotalMinutes:0.##} minutes.",
                exception: exception);
        }
    }

    /// <summary>Admin force-run: one source now, cadence ignored, then pump + publish.</summary>
    public async Task<SnapshotAgentCycle> RunSourceOnceAsync(string key, CancellationToken cancellationToken)
    {
        var source = options.Registry[key];
        if (!source.Enabled)
            throw new InvalidOperationException(
                $"Source '{key}' is disabled (not onboarded / excluded by the host's allowlist) — a force-run " +
                "would bypass exactly the guard that keeps it dark.");

        return await RunAsync(new Work([source], Publish: true, Cleanup: false), forced: true, cancellationToken);
    }

    /// <param name="forced">True when a caller chose <paramref name="work"/>, so nothing is added to it.</param>
    private async Task<SnapshotAgentCycle> RunAsync(Work work, bool forced, CancellationToken cancellationToken)
    {
        // The cycle's row in meta.CycleRuns starts here, before the gate, so a cycle that could not
        // take the gate is recorded too (when a store is already open to record it in).
        var cycleStartedAt = DateTime.UtcNow;
        var cycleId = NextCycleId();

        var gcPauseAtStart = GC.GetTotalPauseDuration();
        var gen2AtStart = GC.CollectionCount(2);

        WriteGateLease? gate = null;
        var tookTheGate = false;
        if (keptGate is not null)
        {
            try
            {
                await keptGate.BeginWorkAsync(cancellationToken);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                // The marker could not be written active, so no work may begin. The lease stays, unless it was lost.
                RecordCycle(cycleId, cycleStartedAt, "GateError", coldStart: false, work.Sources.Count,
                    [], 0, 0, [], publish: null,
                    error: keptGate.LostToken.IsCancellationRequested
                        ? "The write gate was lost before the cycle began."
                        : $"The marker could not be written active: {exception.Message}");
                FlushRunLogIfDueOutsideTheGate(cancellationToken);
                throw;
            }

            gate = keptGate;
        }
        else if (options.WriteGate is not null)
        {
            try
            {
                gate = await SnapshotWriteGate.TryAcquireAsync(options.WriteGate, KeepsGate, cancellationToken);
            }
            catch (SnapshotWriteGateRecoveryRequiredException exception)
                when (exception.Kind == SnapshotWriteGateFailureKind.WaitingToTakeOver)
            {
                // Not a fault: this process goes on by itself soon.
                if (waitingOutHolder != exception.RecordedHolderId)
                {
                    waitingOutHolder = exception.RecordedHolderId;
                    Emit(SnapshotAgentEventLevel.Warning, exception.Message);
                }

                // Decided here already, not only at the take-over: an unconfirmed take-over that landed can be
                // accepted by another user of the gate in this process, which then hands it back clean.
                startOver |= exception.RecordedHolderId != lastHolderId;
                RecordCycle(cycleId, cycleStartedAt, "WaitingToTakeOver", coldStart: false, work.Sources.Count,
                    [], 0, 0, [], publish: null,
                    error: $"Marker holder {exception.RecordedHolderId}, written {exception.RecordedAtUtc:O}.");
                FlushRunLogIfDueOutsideTheGate(cancellationToken);
                return SnapshotAgentCycle.GateUnavailable;
            }
            catch (SnapshotWriteGateRecoveryRequiredException exception)
            {
                // A stuck marker gets its own outcome, so the run log never reads as a normal deploy
                // overlap. Only when a store is open: a process that has just started opens its store
                // under the gate, so it cannot record this; a monitor that reads the gate covers it.
                var outcome = exception.Kind is SnapshotWriteGateFailureKind.UncleanTakeover
                    or SnapshotWriteGateFailureKind.LegacyMarkerNeedsInitialization
                    ? "RecoveryRequired"
                    : "GateError";
                var recorded = exception.RecordedHolderId is null
                    ? ""
                    : $"Marker holder {exception.RecordedHolderId}, written {exception.RecordedAtUtc:O}. ";
                RecordCycle(cycleId, cycleStartedAt, outcome, coldStart: false, work.Sources.Count,
                    [], 0, 0, [], publish: null, error: recorded + exception.Message);
                FlushRunLogIfDueOutsideTheGate(cancellationToken);
                throw;
            }

            if (gate is null)
            {
                if (!KeepsGate)
                {
                    Emit(SnapshotAgentEventLevel.Warning,
                        "Write gate held elsewhere — skipping this cycle (normal during deploy overlap).");
                }
                else if (!saidGateIsHeld)
                {
                    // With KeepGate the other process keeps it until it ends, so this is said once per wait.
                    saidGateIsHeld = true;
                    Emit(SnapshotAgentEventLevel.Warning,
                        "Write gate held by another process, which keeps it until it ends. This process asks again every " +
                        $"{options.GateRetryWait.TotalSeconds:0.##} s.");
                }

                RecordCycle(cycleId, cycleStartedAt, "GateUnavailable", coldStart: false, work.Sources.Count,
                    [], 0, 0, [], publish: null, error: null);
                FlushRunLogIfDueOutsideTheGate(cancellationToken);
                return SnapshotAgentCycle.GateUnavailable;
            }

            tookTheGate = true;
            saidGateIsHeld = false;

            if (gate.Recovered)
            {
                Emit(SnapshotAgentEventLevel.Warning,
                    "Write gate taken back: this process's previous holder finished its work, but its hand-off " +
                    "did not confirm the clean marker (most likely a pause of the whole process).");
            }

            startOver |= gate.TookOver && gate.PreviousHolderId != lastHolderId;
            if (KeepsGate)
            {
                // Another holder worked since this loop held the gate, so its rows are newer than this database's.
                startOver |= lastHolderId is not null && gate.PreviousHolderId != lastHolderId;
                keptGate = gate;
            }

            lastHolderId = gate.HolderId;
            waitingOutHolder = null;

            if (gate.TookOver)
            {
                Emit(SnapshotAgentEventLevel.Warning,
                    $"Write gate taken over: holder {gate.PreviousHolderId} ended without handing it back. This is silent " +
                    $"end number {gate.SilentEndsIn24Hours} within 24 hours; at number " +
                    $"{options.WriteGate.MaxSilentEndsIn24Hours} nobody takes over any more.");
            }
        }

        // Declared outside the try, so the cycle's row can be written from the catch blocks with
        // whatever the cycle managed to do before it failed.
        var coldStart = false;
        var sourceRuns = new List<SnapshotAgentSourceRun>();
        var pumpRuns = new List<SnapshotAgentPumpRun>();
        var ingestFetchedAhead = 0;
        var ingestPeakWidth = 0;
        SnapshotPublishResult? publish = null;
        IReadOnlyList<SnapshotAgentScopedPublishRun> scopedPublishes = [];
        var publishNow = false;
        var ran = false;

        try
        {
            using var linkedCts = gate is null
                ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
                : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, gate.LostToken);
            var token = linkedCts.Token;
            Action? ownershipGuard = gate is null ? null : new Action(gate.EnsureOwnership);

            if (startOver)
            {
                StartOver();
                // This cycle belongs to the new boot id from here on.
                cycleStartedAt = DateTime.UtcNow;
                cycleId = NextCycleId();
                if (!forced)
                    work = WhatIsDue();
            }

            var due = work.Sources;

            coldStart = EnsureStore();

            // One probe per cycle, always — it is lazy, so a registry with no gated source never
            // touches the file system through it. Sharing it across the cycle is the point: every
            // source sees the same picture of the share, and no cycle inherits another's cache.
            var fileMetadata = new DirectoryListingFileMetadataProbe();

            var pumpTables = new Dictionary<string, ReplicationTable>(StringComparer.OrdinalIgnoreCase);

            // The reads between cycles that ended: their rows are merged in their sources' places. One that is not
            // merged because the cycle ends early is thrown away, and its source is due again at once.
            var brought = ReadsGoOn ? reads!.Take(due) : null;
            var merged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // The fan-out. Sources that declare Fetch have their external half dispatched ahead,
            // bounded by degree AND by rows in flight; everything else runs inline exactly as it
            // always has. EVERY callback below lands on the drain's single thread, in registry
            // order, which is what keeps nextDue, sourceRuns and pumpTables plain unsynchronised
            // state — nextDue in particular is a loop FIELD whose corruption would be permanent
            // for the process, not for the cycle.
            SnapshotIngestReport ingest;
            try
            {
                ingest = await SnapshotIngestDispatcher.RunAsync(
                    new SnapshotIngestDispatcherOptions
                    {
                        Store = store!,
                        Sources = due,
                        FileMetadata = fileMetadata,
                        // What the reads between cycles leave, and at least one.
                        Degree = Math.Max(1, options.IngestDegree - (reads?.Running ?? 0)),
                        MaxBufferedRows = (int)Math.Max(1, options.IngestMaxBufferedRows - (reads?.BufferedRows ?? 0)),
                        MaxPerConcurrencyGroup = options.IngestMaxPerConcurrencyGroup,
                        TimeProvider = options.TimeProvider,
                        Prefetched = brought,
                        GroupPlacesTaken = reads?.GroupPlaces(),
                    },
                    outcome =>
                    {
                        var source = outcome.Source;
                        merged.Add(source.Key);
                        ScheduleNext(source, outcome.StartedAt, good: outcome.Failure is null
                            && outcome.Merge!.Status is SnapshotMergeStatus.Succeeded
                                or SnapshotMergeStatus.SkippedSourceUnchanged
                                or SnapshotMergeStatus.SkippedContentUnchanged);

                        if (outcome.Failure is { } exception)
                        {
                            // The merge already wrote its Failed:Exception run record; the loop's job
                            // is to contain the failure so the other sources still run. A fetch that
                            // threw has a Failed:Fetch run record, and a drain that threw before its
                            // merge a Failed:Exception one, both written by the dispatcher's drain. A
                            // one-phase source that threw before reaching a merge wrote nothing, as
                            // it always has.
                            sourceRuns.Add(new SnapshotAgentSourceRun(source.Key, null, exception));
                            Emit(SnapshotAgentEventLevel.Error, "Ingest crashed.", source.Key, exception);
                            return;
                        }

                        var merge = outcome.Merge!;
                        sourceRuns.Add(new SnapshotAgentSourceRun(source.Key, merge, null));

                        if (source.PublishWhenChanged
                            && merge.RowsInserted + merge.RowsUpdated + merge.RowsTombstoned > 0)
                        {
                            publishNow = true;
                            // Still due in the next cycle when this one ends before its publish.
                            nextPublish = DateTimeOffset.MinValue;
                        }

                        // The gate and guard skips are the system working, not a problem — warning
                        // on them would make the healthy steady state the noisiest thing in the log.
                        if (!merge.Succeeded
                            && merge.Status is not (SnapshotMergeStatus.SkippedSourceAbsent
                                or SnapshotMergeStatus.SkippedSourceEmpty
                                or SnapshotMergeStatus.SkippedSourceUnchanged
                                or SnapshotMergeStatus.SkippedContentUnchanged))
                        {
                            Emit(SnapshotAgentEventLevel.Warning,
                                $"Ingest finished {merge.Status} (run {merge.RunId}).", source.Key);
                        }

                        if (merge.RowsRescoped > 0)
                        {
                            Emit(SnapshotAgentEventLevel.Warning,
                                $"{merge.RowsRescoped} row(s) adopted from another _SourceScope — fine once " +
                                "(scope migration), a config error if it repeats (two sources claiming the same keys).",
                                source.Key);
                        }

                        // Pumped when the table has a destination and any of its sources (any scope)
                        // has replication on. Sources that agree make this exactly "this source is on".
                        if (options.Registry.ReplicationFor(source.Table.Name) is { Enabled: true } replication)
                            pumpTables.TryAdd(source.Table.Name, replication);
                    },
                    token);
            }
            finally
            {
                if (brought is not null)
                {
                    RecordGivenUp([.. brought.Where(entry => !merged.Contains(entry.Key)).Select(entry =>
                        (options.Registry[entry.Key], entry.Value with { Outcome = SnapshotFetchOutcome.ThrownAway }))]);
                }
            }

            // The places that these merges freed are used at once, while the cycle sends and publishes.
            if (!token.IsCancellationRequested)
                StartDueReads();

            ingestFetchedAhead = ingest.SourcesFetched;
            ingestPeakWidth = ingest.MaxObservedFetchesInFlight;

            // Width is the thing that silently fails here: a fan-out whose blocking work cannot
            // get threads reaches degree 1 and reports nothing. Say it once per cycle that
            // actually fanned out, so a regression is visible in the log rather than in the clock.
            if (ingest.SourcesFetched > 1)
            {
                Emit(SnapshotAgentEventLevel.Info,
                    $"Ingest fan-out: {ingest.SourcesFetched} source(s) fetched ahead, peak width " +
                    $"{ingest.MaxObservedFetchesInFlight}/{options.IngestDegree} reached after " +
                    $"{ingest.TimeToMaximumWidth.TotalMilliseconds:F0} ms, peak buffer " +
                    $"{ingest.MaxObservedBufferedRows}/{options.IngestMaxBufferedRows} row(s).");
            }

            // Degrading to per-file probing is correct behaviour, not a failure — but it means a
            // folder would not enumerate, which is worth knowing before it becomes an outage.
            if (fileMetadata.FoldersDegradedToPerFileProbing > 0)
            {
                Emit(SnapshotAgentEventLevel.Warning,
                    $"{fileMetadata.FoldersDegradedToPerFileProbing} source folder(s) would not enumerate this " +
                    "cycle; fell back to per-file metadata probing. Feeds still ingest — check share health.");
            }

            // The flip trap's surviving flavor: the load/skip decision runs ONLY at cold
            // start, so a table deferred while replication was OFF stays Deferred through a
            // WARM restart that turns replication ON. The pump below then drains an empty
            // table every cycle — honestly reporting QueueEmpty — while the rows the manifest
            // recorded as owed sit in the published copy indefinitely. Nothing here can fix
            // that safely (hydrating outside a merge is a second residency decision point);
            // what it can do is refuse to be quiet about it. Fires every cycle on purpose,
            // and in dark-launch (DryRun) too: the state is wrong regardless of whether the
            // pump runs. Remediation is a cold start. A host that wipes its write DB at
            // every process start makes each start cold and this state unreachable — there
            // this warning is the tripwire that should never fire; on hosts that reuse
            // estates (local workflows), replication flips must ship as cold starts, never
            // as bare config edits on a warm process.
            foreach (var table in pumpTables.Values.Select(replication => replication.Table))
            {
                if (store!.ReadResidency(table.Name) != SnapshotResidency.Deferred)
                    continue;
                var record = store.ReadDeferredTableRecord(table.Name);
                if (record?.ReplicationPending is > 0)
                {
                    Emit(SnapshotAgentEventLevel.Warning,
                        $"Table {table.Name} is Deferred with {record.ReplicationPending} row(s) recorded as " +
                        "owed to the replication pump, and replication is now enabled. The pump cannot see " +
                        "deferred rows, so they will never drain from here. Cold-start the agent (deploy or " +
                        "swap): the restart will load the table and the pump will perform the full drain.");
                }
            }

            if (!options.DryRun)
            {
                foreach (var replication in pumpTables.Values)
                {
                    if (token.IsCancellationRequested)
                        break;

                    var destination = DestinationFor(replication);
                    // A host's destination is contained to its own table: if its code throws, its rows
                    // wait for the next cycle, and every other table, the publish and the run log go
                    // on. The built-in Cosmos pump is not: a failure ends the cycle, as it always has.
                    var contain = replication.Destination is not null;
                    ApplyForcedPasses(replication, destination, ownershipGuard, contain, token);
                    pumpRuns.Add(await PumpAsync(replication, destination, ownershipGuard, token, contain));
                }
            }

            var publishDue = work.Publish || publishNow;
            if (publishDue && !token.IsCancellationRequested)
            {
                // The gate is what makes publishing to the shared location safe — if the lease
                // was lost mid-cycle, another instance may already be publishing there.
                ownershipGuard?.Invoke();
                try
                {
                    publish = SnapshotPublisher.Publish(store!, new SnapshotPublishOptions
                    {
                        PublishDirectory = options.PublishDirectory,
                        Store = options.PublishStore,
                        SnapshotName = options.SnapshotName,
                        Tables = options.Registry.Tables,
                        Sources = options.Registry.Sources,
                        SortColumns = options.SortColumns,
                        KeepPublishes = options.KeepPublishes,
                        OwnershipGuard = ownershipGuard,
                    });
                }
                catch
                {
                    // It can fail after its commit. The next one then finds nothing to export, so nothing would
                    // tell the scoped sets that their tables changed.
                    scopedPublishesCurrent.Clear();
                    throw;
                }

                nextPublish = options.TimeProvider.GetUtcNow() + options.PublishCadence;
                WarnAboutThePointer("The main published set", publish);

                if (publish.Status == SnapshotPublishStatus.Published)
                    Emit(SnapshotAgentEventLevel.Info,
                        $"Published {publish.ManifestFile} (exported: {string.Join(", ", publish.TablesExported)}).");

                // An un-wired family publishes as valid, EMPTY parquet, which a consumer cannot
                // tell from "no rows today". The manifest carries rowCount for that reason; this
                // says it where operators actually look.
                if (publish.TablesWithNoRows.Count > 0)
                {
                    Emit(SnapshotAgentEventLevel.Warning,
                        $"Published set carries empty table(s): {string.Join(", ", publish.TablesWithNoRows)} — " +
                        "consumers cannot distinguish an un-wired feed from a genuinely empty one.");
                }

                scopedPublishes = PublishScoped(publish, ownershipGuard, token);
            }
            else if (publishDue)
            {
                Emit(SnapshotAgentEventLevel.Warning, "Skipped publish — gate lost or cancellation requested mid-cycle.");
            }

            if (work.Cleanup && !token.IsCancellationRequested)
                CleanUp(ownershipGuard);

            // This cycle's facts, written before the run log flushes so the flush can carry them.
            RecordCycle(cycleId, cycleStartedAt, "Ran", coldStart, due.Count, sourceRuns,
                ingestFetchedAhead, ingestPeakWidth, pumpRuns, publish, error: null);
            ran = true;
            if (!token.IsCancellationRequested)
                firstCycleRan = true;

            // The run log, on its own clock and on this thread. It reads the run tables this cycle
            // just wrote, which is why it lives here and nowhere else: the store is single-connection
            // and the loop is one caller at a time. Skipped while the process is shutting down,
            // because the final flush after the loop covers that. Contained when it fails, because
            // observability must never fail the agent.
            var runLog = cancellationToken.IsCancellationRequested ? null : FlushRunLogIfDue();

            return new SnapshotAgentCycle(true, coldStart, sourceRuns, pumpRuns, publish)
            {
                CycleId = cycleId,
                RunLog = runLog,
                ScopedPublishes = scopedPublishes,
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // A shutdown mid-cycle is not a failure, and the row says so.
            RecordCycle(cycleId, cycleStartedAt, "Cancelled", coldStart, work.Sources.Count, sourceRuns,
                ingestFetchedAhead, ingestPeakWidth, pumpRuns, publish, error: null);
            throw;
        }
        catch (Exception exception)
        {
            var error = exception is OperationCanceledException && gate?.LostToken.IsCancellationRequested == true
                ? "The write gate was lost mid-cycle."
                : exception.Message;
            RecordCycle(cycleId, cycleStartedAt, "Failed", coldStart, work.Sources.Count, sourceRuns,
                ingestFetchedAhead, ingestPeakWidth, pumpRuns, publish, error);
            throw;
        }
        finally
        {
            try
            {
                if (gate is not null)
                {
                    // Every send and publish of a cycle that ran was awaited to its end, so nothing of
                    // it is still on its way. The gate itself refuses this when the lease was lost.
                    if (ran)
                        gate.ConfirmWorkStopped();
                    if (gate == keptGate)
                        await EndTheCycleAsync(gate);
                    else
                        await gate.DisposeAsync();
                }
            }
            finally
            {
                RecordCycleEnd(cycleId, gate, tookTheGate, gcPauseAtStart, gen2AtStart);
            }
        }
    }

    private string NextCycleId() => $"{bootId}-{Interlocked.Increment(ref cycleSequence):D6}";

    /// <summary>
    /// Adds to the cycle's row what is only known after the gate's hand-off: whether the gate was
    /// taken back or taken over, how the hand-off ended and how long it took, and how much the process paused for
    /// garbage collection during the cycle. A long hand-off that follows a long pause points at the
    /// process, not at storage. Contained, like <see cref="RecordCycle"/>.
    /// </summary>
    private void RecordCycleEnd(
        string cycleId, WriteGateLease? gate, bool tookTheGate, TimeSpan gcPauseAtStart, int gen2AtStart)
    {
        if (store is null)
            return;

        try
        {
            store.Execute(
                """
                UPDATE meta.CycleRuns
                SET "GateRecovered" = ?, "GateTookOver" = ?, "HandoffMs" = ?, "HandoffOutcome" = ?, "GcPauseMs" = ?,
                    "Gen2Collections" = ?, "ManagedHeapMb" = ?, "WorkingSetMb" = ?
                WHERE "CycleId" = ?
                """,
                // A kept gate was taken back or over only in the cycle that took it.
                gate is null ? null : tookTheGate && gate.Recovered,
                gate is null ? null : tookTheGate && gate.TookOver,
                gate?.Handoff?.Duration.TotalMilliseconds,
                gate?.Handoff?.Outcome.ToString(),
                (GC.GetTotalPauseDuration() - gcPauseAtStart).TotalMilliseconds,
                GC.CollectionCount(2) - gen2AtStart,
                GC.GetTotalMemory(forceFullCollection: false) / (1024.0 * 1024.0),
                Environment.WorkingSet / (1024.0 * 1024.0),
                cycleId);
        }
        catch (Exception exception)
        {
            Emit(SnapshotAgentEventLevel.Warning,
                $"The hand-off and pause facts of cycle {cycleId} could not be added to meta.CycleRuns.",
                exception: exception);
        }
    }

    /// <summary>
    /// The run log after a cycle that did not pass the gate, on the usual cadence, so blob storage
    /// shows a stall while it lasts. Run-log files belong to this boot, so no gate is needed.
    /// </summary>
    private void FlushRunLogIfDueOutsideTheGate(CancellationToken cancellationToken)
    {
        if (!cancellationToken.IsCancellationRequested)
            FlushRunLogIfDue();
    }

    /// <summary>
    /// The table's destination: the host's own, or a Cosmos destination built once per store from
    /// the table's families and this loop's Cosmos transport.
    /// </summary>
    private IReplicationDestination DestinationFor(ReplicationTable replication)
    {
        if (replication.Destination is { } destination)
            return destination;

        if (!cosmosDestinations.TryGetValue(replication.Table.Name, out var cosmos))
        {
            cosmos = new CosmosReplicationDestination(replication.Table, replication.Families!, cosmosTransport);
            cosmosDestinations.Add(replication.Table.Name, cosmos);
        }

        return cosmos;
    }

    /// <summary>
    /// Marks the rows the destination wants sent again this cycle (<see cref="IReplicationDestination.ForcedPasses"/>).
    /// Only scopes that are switched on: a pass over a scope that is off would wait in the queue and
    /// fire as a full the moment the scope is switched on.
    /// </summary>
    private void ApplyForcedPasses(
        ReplicationTable replication,
        IReplicationDestination destination,
        Action? ownershipGuard,
        bool contain,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<ReplicationForcedPass> passes;
        try
        {
            passes = destination.ForcedPasses(options.TimeProvider.GetUtcNow());
        }
        catch (Exception exception) when (contain && IsContainable(exception, cancellationToken))
        {
            Emit(SnapshotAgentEventLevel.Error,
                $"Pump {replication.Table.Name}: destination {destination.Name} failed to give its forced " +
                "passes; the table is pumped without them this cycle.",
                exception: exception);
            return;
        }

        if (passes.Count == 0)
            return;

        // A Deferred table's rows live in the published copy, so a pass would queue none of them.
        if (store!.ReadResidency(replication.Table.Name) == SnapshotResidency.Deferred)
        {
            Emit(SnapshotAgentEventLevel.Warning,
                $"Pump {replication.Table.Name}: {destination.Name} asked for {passes.Count} forced pass(es), but the " +
                "table is Deferred: its rows live in the published copy and none can be queued. They will be once a " +
                "merge loads the table.");
            return;
        }

        foreach (var pass in passes)
        {
            IReadOnlyList<string?> scopes = replication.Scopes is null
                ? [pass.Scope]
                : pass.Scope is null
                    ? [.. replication.Scopes]
                    : replication.Scopes.Contains(pass.Scope, StringComparer.OrdinalIgnoreCase) ? [pass.Scope] : [];

            foreach (var scope in scopes)
            {
                // A store write: the gate must still be ours.
                ReplicationSendContext.EnsureOwnership(ownershipGuard);
                var marked = store!.ForceReplication(replication.Table, scope, pass.NotReplicatedSince);
                if (marked > 0)
                {
                    Emit(SnapshotAgentEventLevel.Info,
                        $"Pump {replication.Table.Name}: forced pass for {(scope is null ? "every scope" : $"scope {scope}")} " +
                        $"queued {marked} row(s) not sent since {pass.NotReplicatedSince:u}.");
                }
            }
        }
    }

    /// <summary>
    /// A failure of a host's destination code, which stays with its table. Losing the write gate and
    /// shutting down are not: they end the cycle.
    /// </summary>
    private static bool IsContainable(Exception exception, CancellationToken token) =>
        exception is not ReplicationOwnershipLostException
        && !(exception is OperationCanceledException && token.IsCancellationRequested);

    private async Task<SnapshotAgentPumpRun> PumpAsync(
        ReplicationTable replication,
        IReplicationDestination destination,
        Action? ownershipGuard,
        CancellationToken cancellationToken,
        bool contain)
    {
        var table = replication.Table;
        var maxInFlightRows = replication.MaxInFlightRows;
        var batches = new List<ReplicationRunResult>();

        // The drain (cursor paging + systemic-failure breaker + batch and time bounds) lives in
        // the replicator so every caller — this loop and the dev harness alike — rehearses the
        // SAME outage behavior. Timed by the system clock, like every run record.
        var startedAt = DateTime.UtcNow;
        ReplicationDrainResult drain;
        try
        {
            drain = await pump!.DrainAsync(
                new SnapshotReplicatorOptions
                {
                    Table = table,
                    Destination = destination,
                    BatchSize = replication.BatchSize,
                    MaxInFlightRows = maxInFlightRows,
                    OwnershipGuard = ownershipGuard,
                    TimeLimit = replication.TimeLimit,
                    Scopes = replication.Scopes,
                    TimeProvider = options.TimeProvider,
                },
                maxBatches: options.MaxPumpBatchesPerCycle,
                onBatch: batch =>
                {
                    batches.Add(batch);
                    if (batch.Failed > 0)
                        Emit(SnapshotAgentEventLevel.Warning,
                            $"Pump {table.Name}: {batch.Failed} row(s) failed this batch (per-row ledger; dead-letters at {SnapshotStore.MaxReplicationAttempts}).");
                },
                cancellationToken);
        }
        catch (ReplicationDestinationFailedException exception) when (contain)
        {
            // Only what the destination itself threw: a store failure is not the destination's, and
            // ends the cycle as it always has.
            Emit(SnapshotAgentEventLevel.Error,
                $"Pump {table.Name}: destination {destination.Name} failed after {batches.Count} batch(es); the rows " +
                "still queued wait for the next cycle, and the rest of the cycle goes on.",
                exception: exception);

            // What the batches recorded before the failure stays recorded, so the run says so.
            return new SnapshotAgentPumpRun(
                table.Name, batches.Count, batches.Sum(b => b.RowsRead), batches.Sum(b => b.Upserted),
                batches.Sum(b => b.Deleted), batches.Sum(b => b.Excluded), batches.Sum(b => b.Failed), Drained: false,
                batches.Sum(b => b.RemoteAttemptedRows), batches.Sum(b => b.RemoteFailedRows),
                batches.Select(b => b.MaxObservedInFlightRows).DefaultIfEmpty().Max(), batches.Sum(b => b.RequestCharge),
                batches.Sum(b => b.ThrottledRequests),
                TimeSpan.FromTicks(batches.Sum(b => b.CosmosOperationTime.Ticks)),
                TimeSpan.FromTicks(batches.Sum(b => b.BookkeepingTime.Ticks)),
                StopReason: "DestinationFailed", StartedAt: startedAt, FinishedAt: DateTime.UtcNow,
                Held: batches.Sum(b => b.Held), Postponed: batches.Sum(b => b.Postponed));
        }

        if (drain.Stopped == ReplicationDrainStop.SystemicFailure)
            Emit(SnapshotAgentEventLevel.Error,
                $"Pump {table.Name}: every row that attempted a {destination.Name} op failed — treating as a systemic " +
                $"{destination.Name} failure and stopping this cycle's drain (retries next cycle).");
        else if (drain.Stopped == ReplicationDrainStop.BatchBound)
            Emit(SnapshotAgentEventLevel.Warning,
                $"Pump {table.Name}: drain bound reached ({drain.Batches} batches) — the rest rolls to the next cycle.");
        else if (drain.Stopped == ReplicationDrainStop.RetryPending && !(drain.Failed == 0 && drain.Held > 0))
            Emit(SnapshotAgentEventLevel.Warning,
                $"Pump {table.Name}: cursor scan complete with retryable failed row(s) still dirty — retries next cycle.");
        else if (drain.Stopped == ReplicationDrainStop.TimeLimit)
            Emit(SnapshotAgentEventLevel.Info,
                $"Pump {table.Name}: time limit of {replication.TimeLimit} reached after {drain.Batches} batch(es); " +
                $"{drain.Postponed} row(s) read but not started — the rest rolls to the next cycle.");

        if (drain.Held > 0)
            Emit(SnapshotAgentEventLevel.Info,
                $"Pump {table.Name}: {destination.Name} held {drain.Held} row(s) back; they stay queued.");

        // A drained queue with dead-letters is the settled-vs-drained divergence: the pump's
        // own predicate no longer sees these rows, so without this line nothing anywhere says
        // they exist — until a cold start declines to defer the table and nobody knows why.
        if (drain.DeadLettered > 0)
            Emit(SnapshotAgentEventLevel.Warning,
                $"Pump {table.Name}: {drain.DeadLettered} row(s) are dead-lettered — unreplicated but past " +
                $"{SnapshotStore.MaxReplicationAttempts} attempts, invisible to the drain. They also block " +
                "this table's cold-start deferral. Reset the failure ledger (or ship a content change) to retry.");

        if (drain.RowsRead > 0)
        {
            var groupShape = drain.GroupsRead > 0
                ? $", groups {drain.GroupsRead}, source rows loaded {drain.SourceRowsLoaded}"
                : string.Empty;
            Emit(SnapshotAgentEventLevel.Info,
                $"Pump {table.Name}: read {drain.RowsRead} row(s), remote attempted {drain.RemoteAttemptedRows}, " +
                $"failed {drain.Failed}, max in flight {drain.MaxObservedInFlightRows}/{maxInFlightRows}, " +
                $"request charge {drain.RequestCharge:F2}, bookkeeping {drain.BookkeepingTime.TotalMilliseconds:F1} ms" +
                $"{groupShape}.");
        }

        return new SnapshotAgentPumpRun(
            table.Name, drain.Batches, drain.RowsRead, drain.Upserted, drain.Deleted,
            drain.Excluded, drain.Failed, drain.Drained, drain.RemoteAttemptedRows,
            drain.RemoteFailedRows, drain.MaxObservedInFlightRows, drain.RequestCharge,
            drain.ThrottledRequests, drain.CosmosOperationTime, drain.BookkeepingTime,
            drain.GroupsRead, drain.SourceRowsLoaded, drain.GroupsRecomputed,
            drain.DeadLettered, drain.Stopped.ToString(), startedAt, DateTime.UtcNow,
            drain.Held, drain.Postponed);
    }

    /// <summary>Opens (or rebuilds) the write DB. Returns true when this was a cold start that restored from the published set.</summary>
    private SnapshotStoreOptions StoreOptions() => new()
    {
        DatabasePath = options.WriteDatabasePath,
        ExtensionDirectory = options.ExtensionDirectory,
        ExtensionDirectories = options.ExtensionDirectories,
        // The run log's credential stands in when the publish tier is local but the run log is a
        // container, so the store still provisions the azure extension and holds a credential.
        AzureConnectionString = options.AzureConnectionString ?? options.RunLog?.AzureConnectionString,
        ConfigureConnection = options.ConfigureStoreConnection,
    };

    private bool EnsureStore()
    {
        if (store is not null)
            return false;

        var existed = File.Exists(options.WriteDatabasePath);
        try
        {
            store = SnapshotStore.Open(StoreOptions());
        }
        catch (SnapshotSchemaMismatchException exception)
        {
            Emit(SnapshotAgentEventLevel.Warning,
                $"Write DB schema v{exception.Actual} != v{exception.Expected} — rebuilding from the published set.",
                exception: exception);
            DeleteWriteDatabase();
            store = SnapshotStore.Open(StoreOptions());
            existed = false;
        }
        catch (DuckDB.NET.Data.DuckDBException exception) when (existed)
        {
            // A write DB that won't OPEN (corruption after a hard crash, torn WAL replay) is
            // exactly what rebuild-from-published exists for — wedging in retry-forever
            // while a clean seed sits in the publish directory would be absurd. IO-level
            // errors (file locked by another process, permissions) are NOT this: File.Delete
            // will throw on those and the cycle fails loudly instead of deleting a live file.
            Emit(SnapshotAgentEventLevel.Warning,
                "Write DB failed to open — presuming corruption; deleting and rebuilding from the published set.",
                exception: exception);
            DeleteWriteDatabase();
            store = SnapshotStore.Open(StoreOptions());
            existed = false;
        }

        // The run log's own credential, when it has one. Scoped to the run-log root, so it changes
        // nothing for the publish tier.
        if (options.RunLog is { } runLog)
            SnapshotRunLog.ApplyCredential(store, runLog);

        foreach (var table in options.Registry.Tables)
            store.EnsureTable(table);

        pump = new SnapshotReplicator(store);
        cosmosTransport = options.ReplicationTransport
                          ?? (cosmosClient is null ? null : new CosmosClientSnapshotTransport(cosmosClient));
        cosmosDestinations.Clear();

        var coldStart = !existed;
        if (coldStart)
        {
            // The slot-swap / new-instance story: local disk is empty, the published set is
            // the seed. Bookkeeping columns are published, so replication state survives and
            // the next pump writes zero Cosmos ops for unchanged data.
            // The registry overload, so qualified quiet tables stay deferred to the published
            // copy instead of being downloaded just to sit unread until the next deploy.
            try
            {
                var rebuild = SnapshotRebuild.Execute(store, options.Registry, options.PublishDirectory,
                    options.SnapshotName, options.PublishStore);
                Emit(SnapshotAgentEventLevel.Info,
                    rebuild.ManifestFile is null
                        ? rebuild.PublishesSkipped.Count > 0
                            ? $"Cold start: no compatible v4 seed (ignored {rebuild.PublishesSkipped.Count} pre-v4 publish(es)) — rebuilding from sources."
                            : "Cold start: nothing published yet — starting from an empty write DB."
                        : $"Cold start: rebuilt {rebuild.TotalRows} row(s) across {rebuild.TablesLoaded.Count} table(s) from {rebuild.ManifestFile}."
                          + (rebuild.TablesDeferred.Count > 0
                              ? $" {rebuild.TablesDeferred.Count} table(s) stay deferred to the published copy" +
                                $" ({rebuild.TablesDeferred.Sum(t => t.Rows)} row(s) not downloaded)."
                              : string.Empty));
            }
            catch
            {
                // Never half-start. A failed cold-start rebuild (publish tier unreachable,
                // every kept set torn) must not leave this fresh, EMPTY store behind: the
                // next cycle would find the file, skip the rebuild, run sources against an
                // empty all-resident estate, and publish that over the real set. Drop the
                // store AND the just-created file so the next cycle retries the FULL cold
                // start — with the loop's backoff, a tier that is briefly unreachable at
                // boot means the boot waits until it is back, nothing less.
                DeleteWriteDatabase();
                throw;
            }
        }

        return coldStart;
    }

    private void DeleteWriteDatabase()
    {
        store?.Dispose();
        store = null;
        pump = null;
        cosmosDestinations.Clear();
        // WAL first: a crash between the two deletes must never leave an orphaned WAL for
        // DuckDB to replay against the NEXT fresh database file. (DB-without-WAL is safe —
        // it is about to be deleted or rebuilt either way.)
        var wal = options.WriteDatabasePath + ".wal";
        if (File.Exists(wal)) File.Delete(wal);
        if (File.Exists(options.WriteDatabasePath)) File.Delete(options.WriteDatabasePath);
    }

    /// <summary>
    /// Another process worked last, so the rows in this write database are older than what that process sent and
    /// published. Deletes the database and forgets the schedule, so the cycle goes on as after a start: it
    /// loads the published set and reads every source.
    ///
    /// <para>The run log goes on under a new boot id. Its file is always written again from the whole database, so
    /// under the old id the next flush would replace the old rows.</para>
    /// </summary>
    private void StartOver()
    {
        if (store is not null)
        {
            FlushRunLog("before beginning again");
            bootStartedAt = DateTime.UtcNow;
            bootId = SnapshotRunLog.NewBootId(bootStartedAt);
            nextRunLogFlush = DateTimeOffset.MinValue;
            runLogFlushedThrough = null;
            runLogPrunedOn = null;
            Emit(SnapshotAgentEventLevel.Warning,
                "Another process worked since this one held the write gate: deleting the write database and " +
                $"beginning again from the published set, with boot id {bootId}.");
        }

        // Reads between cycles are thrown away when the gate is lost, so normally none is left here.
        RecordGivenUp(reads?.GiveUpAll(SnapshotFetchOutcome.ThrownAway) ?? []);
        DeleteWriteDatabase();
        nextDue.Clear();
        nextPublish = DateTimeOffset.MinValue;
        scopedPublishesCurrent.Clear();
        firstCycleRan = false;
        startOver = false;
    }

    /// <summary>Flushes the run log when its cadence has elapsed. Null when it is off or not due.</summary>
    private SnapshotRunLogFlushResult? FlushRunLogIfDue()
    {
        if (options.RunLog is null || nextRunLogFlush > options.TimeProvider.GetUtcNow())
            return null;
        var result = FlushRunLog("cadence");
        if (result is not null)
            PruneRunLogIfDue();
        return result;
    }

    /// <summary>
    /// Once per UTC day, right after a cadence flush that succeeded: deletes the flushed rows of
    /// earlier days from the write DB's run tables (<see cref="SnapshotRunLog.Prune"/>). Never
    /// before the first flush that wrote, so nothing is deleted until the run log has proven it can
    /// copy rows out; never at shutdown, which does the minimum. Contained: a prune that fails is a
    /// warning, and the day is marked before the attempt so it is retried tomorrow, not per flush.
    /// </summary>
    private void PruneRunLogIfDue()
    {
        if (store is null || runLogFlushedThrough is not { } flushedThrough)
            return;

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        if (runLogPrunedOn == today)
            return;

        runLogPrunedOn = today;
        try
        {
            var pruned = SnapshotRunLog.Prune(store, flushedThrough, today);
            if (pruned.Total > 0)
            {
                var detail = string.Join(", ", pruned.RowsDeleted
                    .Where(entry => entry.Value > 0)
                    .Select(entry => $"{entry.Key} {entry.Value}"));
                Emit(SnapshotAgentEventLevel.Info,
                    $"Run log: pruned {pruned.Total} flushed row(s) from days before {today:yyyy-MM-dd} out of the " +
                    $"write DB ({detail}) in {pruned.Elapsed.TotalMilliseconds:F0} ms; the newest row per source stays.");
            }
        }
        catch (Exception exception)
        {
            Emit(SnapshotAgentEventLevel.Warning,
                "Run log: pruning the write DB's run tables failed. The cycle and the run log are unaffected; " +
                "the first cadence flush of the next day retries.",
                exception: exception);
        }
    }

    /// <summary>
    /// One flush attempt, contained. The next due time moves BEFORE the attempt, so a destination
    /// that keeps failing is retried at the cadence and warns at the cadence, never every cycle:
    /// a missing container is loud every few minutes and heals itself once the container appears.
    /// </summary>
    private SnapshotRunLogFlushResult? FlushRunLog(string reason)
    {
        var runLog = options.RunLog;
        if (runLog is null || store is null)
            return null;

        nextRunLogFlush = options.TimeProvider.GetUtcNow() + runLog.Cadence;
        try
        {
            var result = SnapshotRunLog.Flush(
                store, runLog, options.SnapshotName, bootId, bootStartedAt, runLogFlushedThrough);
            runLogFlushedThrough = result.FlushedThrough;
            if (!result.Skipped)
            {
                Emit(SnapshotAgentEventLevel.Info,
                    $"Run log: {result.RowsWritten} row(s) written to {result.FilesWritten.Count} file(s) under " +
                    $"{runLog.Store.Root} in {result.Elapsed.TotalMilliseconds:F0} ms ({reason}).");
            }
            return result;
        }
        catch (Exception exception)
        {
            // A warning, never a failed cycle. The destination is named; the credential never is.
            Emit(SnapshotAgentEventLevel.Warning,
                $"Run log: flush to {runLog.Store.Root} failed ({reason}). The cycle is unaffected and the " +
                "next due flush retries. If the destination is a container, an operator must create it first.",
                exception: exception);
            return null;
        }
    }

    /// <summary>
    /// Writes the cycle's row in <c>meta.CycleRuns</c>: what the cycle did, as recorded facts.
    /// <c>SourcesRun</c> counts sources that reached a merge (their own outcome is in
    /// <c>meta.SyncRuns</c>); <c>SourcesFailed</c> counts sources that crashed before one. A
    /// source whose fetch crashed is counted as failed, and its <c>Failed:Fetch</c> row in
    /// <c>meta.SyncRuns</c> names it; one whose drain crashed after a good fetch has a
    /// <c>Failed:Exception</c> row. Then one
    /// row per pumped table in <c>meta.PumpRuns</c>: the facts the cycle row sums, and the ones a
    /// sum cannot keep. Only when the store is open, which it is not for a cycle that failed to
    /// open it. Contained: a row that cannot be written is a warning, and the cycle's own outcome
    /// stands.
    /// </summary>
    private void RecordCycle(
        string cycleId, DateTime startedAt, string outcome, bool coldStart, int sourcesDue,
        IReadOnlyList<SnapshotAgentSourceRun> sources, int ingestFetchedAhead, int ingestPeakWidth,
        IReadOnlyList<SnapshotAgentPumpRun> pumps, SnapshotPublishResult? publish, string? error)
    {
        if (store is null)
            return;

        try
        {
            store.Execute(
                """
                INSERT INTO meta.CycleRuns
                ("CycleId", "StartedAt", "FinishedAt", "Outcome", "ColdStart",
                 "SourcesDue", "SourcesRun", "SourcesFailed", "IngestFetchedAhead", "IngestPeakWidth",
                 "PumpTables", "PumpBatches", "PumpRowsRead", "PumpUpserted", "PumpDeleted", "PumpFailed",
                 "PumpDeadLettered", "PumpRequestCharge", "PumpThrottledRequests", "PumpCosmosMs", "PumpBookkeepingMs",
                 "PublishStatus", "PublishId", "Error")
                VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
                """,
                cycleId, startedAt, DateTime.UtcNow, outcome, coldStart,
                sourcesDue,
                sources.Count(run => run.Merge is not null),
                sources.Count(run => run.Error is not null),
                ingestFetchedAhead, ingestPeakWidth,
                pumps.Count,
                pumps.Sum(pump => pump.Batches),
                pumps.Sum(pump => (long)pump.RowsRead),
                pumps.Sum(pump => (long)pump.Upserted),
                pumps.Sum(pump => (long)pump.Deleted),
                pumps.Sum(pump => (long)pump.Failed),
                pumps.Sum(pump => (long)pump.DeadLettered),
                pumps.Sum(pump => pump.RequestCharge),
                pumps.Sum(pump => pump.ThrottledRequests),
                pumps.Sum(pump => pump.CosmosOperationTime.TotalMilliseconds),
                pumps.Sum(pump => pump.BookkeepingTime.TotalMilliseconds),
                publish?.Status.ToString(), publish?.PublishId, error);

            // A pump run that carries no time of its own (a caller built the record by hand) is
            // placed at the cycle's start, so it always lands in the cycle's day file.
            foreach (var pump in pumps)
            {
                store.Execute(
                    """
                    INSERT INTO meta.PumpRuns
                    ("CycleId", "Table", "StartedAt", "FinishedAt",
                     "Batches", "RowsRead", "Upserted", "Deleted", "Excluded", "Failed", "DeadLettered",
                     "Drained", "StopReason", "RemoteAttemptedRows", "RemoteFailedRows", "MaxObservedInFlightRows",
                     "RequestCharge", "ThrottledRequests", "CosmosMs", "BookkeepingMs",
                     "GroupsRead", "SourceRowsLoaded", "GroupsRecomputed")
                    VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
                    """,
                    cycleId, pump.Table,
                    pump.StartedAt == default ? startedAt : pump.StartedAt,
                    pump.FinishedAt == default ? null : pump.FinishedAt,
                    pump.Batches, (long)pump.RowsRead, (long)pump.Upserted, (long)pump.Deleted, (long)pump.Excluded,
                    (long)pump.Failed, (long)pump.DeadLettered,
                    pump.Drained, pump.StopReason, (long)pump.RemoteAttemptedRows, (long)pump.RemoteFailedRows,
                    pump.MaxObservedInFlightRows,
                    pump.RequestCharge, pump.ThrottledRequests,
                    pump.CosmosOperationTime.TotalMilliseconds, pump.BookkeepingTime.TotalMilliseconds,
                    pump.GroupsRead, (long)pump.SourceRowsLoaded, pump.GroupsRecomputed);
            }
        }
        catch (Exception exception)
        {
            Emit(SnapshotAgentEventLevel.Warning,
                $"The cycle record {cycleId} could not be written in full to meta.CycleRuns and meta.PumpRuns.",
                exception: exception);
        }
    }

    private DateTimeOffset NextDueFor(string key) => nextDue.GetValueOrDefault(key, DateTimeOffset.MinValue);

    private void ScheduleNext(SnapshotSource source, DateTimeOffset readStartedAt, bool good)
    {
        var now = options.TimeProvider.GetUtcNow();
        nextDue[source.Key] = source.QuietHours?.NextDue(source.Cadence, readStartedAt, good, now) ?? now + source.Cadence;
    }

    private TimeSpan ComputeWait()
    {
        var now = options.TimeProvider.GetUtcNow();
        var next = KeepsGate && nextCleanup < nextPublish ? nextCleanup : nextPublish;
        var readsGoOn = ReadsGoOn;
        foreach (var source in options.Registry.Sources)
        {
            if (!source.Enabled) continue;
            var dueAt = NextDueFor(source.Key);

            // A read between cycles that runs, or is due and waits for a place, wakes the loop when a read ends.
            if (readsGoOn && source.ReadBetweenCycles && (reads!.Holds(source) || dueAt <= now)) continue;
            if (dueAt < next) next = dueAt;
        }

        var wait = next - now;
        if (wait < TimeSpan.Zero) wait = TimeSpan.Zero;
        return wait > options.MaxIdleWait ? options.MaxIdleWait : wait;
    }

    /// <summary>
    /// The wait between two passes of <see cref="RunAsync"/>. It also ends when a read between cycles ends and when the
    /// kept gate is lost, unless <paramref name="wakeEarly"/> is false: after a failed cycle the loop waits the full time.
    /// </summary>
    private async Task<bool> WaitAsync(TimeSpan wait, bool wakeEarly, CancellationToken cancellationToken)
    {
        if (!wakeEarly || (reads is null && keptGate is null))
            return await WaitAsync(wait, cancellationToken);

        using var woken = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, keptGate?.LostToken ?? CancellationToken.None);
        try
        {
            if (wait > TimeSpan.Zero)
            {
                var delay = Task.Delay(wait, options.TimeProvider, woken.Token);
                await (reads?.AnyEnds() is { } readEnded ? Task.WhenAny(delay, readEnded) : delay);
            }
        }
        catch (OperationCanceledException)
        {
            // Stopped, or the gate was lost: the next pass deals with it.
        }
        finally
        {
            // Ends the delay's timer when a read woke the loop.
            woken.Cancel();
        }

        return !cancellationToken.IsCancellationRequested;
    }

    private async Task<bool> WaitAsync(TimeSpan wait, CancellationToken cancellationToken)
    {
        try
        {
            if (wait > TimeSpan.Zero)
                await Task.Delay(wait, options.TimeProvider, cancellationToken);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>
    /// Publishes each scoped set that needs it, after the main publish and under the same gate.
    ///
    /// <para><b>When one needs it.</b> When the main publish exported one of its tables: the main publisher
    /// exports a table exactly when its rows changed, so that is the signal. And once per process and after a
    /// main publish that failed, because what its store holds is then not known. Every other cycle skips it without a storage call,
    /// which matters: a publish lists its store and reads its newest manifest, and this runs at the main cadence
    /// with the gate held.</para>
    ///
    /// <para><b>Failure is contained.</b> The main set is already committed when this runs, and a reader of a
    /// scoped set must never be able to stop the estate. An error is an event and a <c>meta.PublishRuns</c> row
    /// (the publisher writes it); the set is tried again at the next publish. Losing the gate is not contained:
    /// that ends the cycle like anywhere else.</para>
    /// </summary>
    private IReadOnlyList<SnapshotAgentScopedPublishRun> PublishScoped(
        SnapshotPublishResult main, Action? ownershipGuard, CancellationToken token)
    {
        if (options.ScopedPublishes.Count == 0)
            return [];

        var runs = new List<SnapshotAgentScopedPublishRun>();

        // Before the first of them, so that a set this cycle does not reach is still owed in the next one.
        scopedPublishesCurrent.ExceptWith(options.ScopedPublishes
            .Where(scoped => main.TablesExported.Any(exported =>
                scoped.Tables.Contains(exported, StringComparer.OrdinalIgnoreCase)))
            .Select(scoped => scoped.SnapshotName));

        foreach (var scoped in options.ScopedPublishes)
        {
            if (token.IsCancellationRequested)
                break;

            if (scopedPublishesCurrent.Contains(scoped.SnapshotName))
                continue;

            // Another instance may be publishing here if the lease was lost mid-cycle.
            ownershipGuard?.Invoke();

            try
            {
                var tables = options.Registry.Tables
                    .Where(table => scoped.Tables.Contains(table.Name, StringComparer.OrdinalIgnoreCase))
                    .ToList();

                var result = SnapshotPublisher.Publish(store!, new SnapshotPublishOptions
                {
                    PublishDirectory = scoped.PublishDirectory,
                    Store = scoped.Store,
                    SnapshotName = scoped.SnapshotName,
                    Tables = tables,
                    Sources = [.. options.Registry.Sources.Where(source =>
                        scoped.Tables.Contains(source.Table.Name, StringComparer.OrdinalIgnoreCase)
                        && (scoped.SourceScope is null || source.SourceScope == scoped.SourceScope))],
                    SortColumns = options.SortColumns?
                        .Where(sort => scoped.Tables.Contains(sort.Key, StringComparer.OrdinalIgnoreCase))
                        .ToDictionary(sort => sort.Key, sort => sort.Value),
                    KeepPublishes = scoped.KeepPublishes,
                    ScopedToItsTables = true,
                    OnlySourceScope = scoped.SourceScope,
                    OwnershipGuard = ownershipGuard,
                });

                // One whose pointer is out of date runs again at the next publish, which repairs it.
                if (!WarnAboutThePointer($"Scoped publish '{scoped.SnapshotName}'", result))
                    scopedPublishesCurrent.Add(scoped.SnapshotName);
                runs.Add(new SnapshotAgentScopedPublishRun(scoped.SnapshotName, result, Error: null));

                if (result.Status == SnapshotPublishStatus.Published)
                    Emit(SnapshotAgentEventLevel.Info,
                        $"Scoped publish '{scoped.SnapshotName}': published {result.ManifestFile} " +
                        $"(exported: {string.Join(", ", result.TablesExported)}).");

                if (scoped.SourceScope is not null && result.Status == SnapshotPublishStatus.Published
                    && result.TablesWithNoRows.Count > 0)
                    Emit(SnapshotAgentEventLevel.Warning,
                        $"Scoped publish '{scoped.SnapshotName}': no row has the scope '{scoped.SourceScope}' in " +
                        $"{string.Join(", ", result.TablesWithNoRows)}.");
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                runs.Add(new SnapshotAgentScopedPublishRun(scoped.SnapshotName, Publish: null, exception));
                Emit(SnapshotAgentEventLevel.Error,
                    $"Scoped publish '{scoped.SnapshotName}' failed and is tried again at the next publish: " +
                    $"{exception.Message} The main published set and this cycle are not affected.",
                    exception: exception);
            }
        }

        return runs;
    }

    /// <summary>True when the set is complete, but its pointer still names an older one.</summary>
    private bool WarnAboutThePointer(string set, SnapshotPublishResult result)
    {
        if (result.StablePointerError is null)
            return false;

        Emit(SnapshotAgentEventLevel.Warning,
            $"{set} is complete ({result.ManifestFile}), but its pointer could not be written. Readers of the pointer see " +
            $"the previous set until the next publish repairs it: {result.StablePointerError}");
        return true;
    }

    /// <summary>
    /// Refuses, at construction, every scoped publish that could not work or could damage another set. Each of
    /// these would otherwise show up as an error at every publish, or as files deleted by another set's retention.
    /// </summary>
    private static void ValidateScopedPublishes(SnapshotAgentOptions options)
    {
        if (options.ScopedPublishes.Count == 0)
            return;

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { options.SnapshotName };
        var locations = new List<(string Name, string Root)> { ("the main set", RootOf(options.PublishStore, options.PublishDirectory)) };
        var registered = options.Registry.Tables.Select(table => table.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var scoped in options.ScopedPublishes)
        {
            if (string.IsNullOrWhiteSpace(scoped.SnapshotName) || !names.Add(scoped.SnapshotName))
                throw new SnapshotScopedPublishConfigurationException(
                    $"Scoped publish '{scoped.SnapshotName}': its name must be set and differ from the main set's and " +
                    "from every other scoped publish's. The run records tell the sets apart by name.");

            if (scoped.Tables.Count == 0)
                throw new SnapshotScopedPublishConfigurationException($"Scoped publish '{scoped.SnapshotName}' names no table.");

            var repeated = scoped.Tables.GroupBy(table => table, StringComparer.OrdinalIgnoreCase)
                .Where(group => group.Count() > 1).Select(group => group.Key).ToList();
            if (repeated.Count > 0)
                throw new SnapshotScopedPublishConfigurationException(
                    $"Scoped publish '{scoped.SnapshotName}' names table(s) more than once: {string.Join(", ", repeated)}.");

            var unknown = scoped.Tables.Where(table => !registered.Contains(table)).ToList();
            if (unknown.Count > 0)
                throw new SnapshotScopedPublishConfigurationException(
                    $"Scoped publish '{scoped.SnapshotName}' names table(s) the registry does not have: {string.Join(", ", unknown)}.");

            var deferrable = scoped.Tables.Where(options.Registry.IsTableDeferredCapable).ToList();
            if (deferrable.Count > 0)
                throw new SnapshotScopedPublishConfigurationException(
                    $"Scoped publish '{scoped.SnapshotName}' cannot carry table(s) that can be Deferred: " +
                    $"{string.Join(", ", deferrable)}. Their rows may exist only in the main published copy, and a " +
                    "scoped publish exports from the write database.");

            ValidateScope(scoped, options.Registry);

            var root = RootOf(scoped.Store, scoped.PublishDirectory);
            foreach (var (otherName, otherRoot) in locations)
            {
                if (LocationsOverlap(root, otherRoot))
                    throw new SnapshotScopedPublishConfigurationException(
                        $"Scoped publish '{scoped.SnapshotName}' is published at '{root}', which is the same place as, " +
                        $"or inside, or around the place of {otherName} ('{otherRoot}'). A publisher owns its place " +
                        "exclusively: its retention deletes every parquet file there that its own manifests do not name.");
            }

            locations.Add(($"scoped publish '{scoped.SnapshotName}'", root));
        }
    }

    /// <summary>Refuses a set that could give its reader another owner's rows, or none without saying so.</summary>
    private static void ValidateScope(SnapshotScopedPublish scoped, SourceRegistry registry)
    {
        if (scoped.SourceScope is not null && scoped.AllScopes)
            throw new SnapshotScopedPublishConfigurationException(
                $"Scoped publish '{scoped.SnapshotName}': set SourceScope or AllScopes, not both.");

        foreach (var table in scoped.Tables)
        {
            var scopes = registry.Sources
                .Where(source => source.Table.Name.Equals(table, StringComparison.OrdinalIgnoreCase))
                .Select(source => source.SourceScope)
                .ToList();

            if (scoped.SourceScope is null && !scoped.AllScopes && scopes.Any(scope => scope is not null))
                throw new SnapshotScopedPublishConfigurationException(
                    $"Scoped publish '{scoped.SnapshotName}': the rows of table '{table}' have scopes " +
                    $"({string.Join(", ", scopes.Select(scope => scope ?? "<null>"))}). Set SourceScope to carry one of them, " +
                    "or AllScopes to carry them all.");

            if (scoped.SourceScope is not null && !scopes.Contains(scoped.SourceScope))
                throw new SnapshotScopedPublishConfigurationException(
                    $"Scoped publish '{scoped.SnapshotName}': no source of table '{table}' has the scope " +
                    $"'{scoped.SourceScope}'. The set would be empty.");
        }
    }

    private static string RootOf(PublishStore? publishStore, string publishDirectory)
    {
        var root = publishStore?.Root ?? publishDirectory;
        if (!PublishPath.IsRemote(root))
            root = Path.GetFullPath(root);

        return root.Replace('\\', '/').TrimEnd('/');
    }

    private static bool LocationsOverlap(string first, string second) =>
        first.Equals(second, StringComparison.OrdinalIgnoreCase)
        || first.StartsWith(second + "/", StringComparison.OrdinalIgnoreCase)
        || second.StartsWith(first + "/", StringComparison.OrdinalIgnoreCase);

    private void Emit(SnapshotAgentEventLevel level, string message, string? sourceKey = null, Exception? exception = null)
    {
        try
        {
            options.OnEvent?.Invoke(new SnapshotAgentEvent(level, message, sourceKey, exception));
        }
        catch
        {
            // An observability callback must never take the agent down.
        }
    }

    public void Dispose()
    {
        store?.Dispose();
        store = null;
        pump = null;
        cosmosDestinations.Clear();
    }
}
