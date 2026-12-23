namespace ShiftSoftware.ADP.Hawta;

/// <summary>
/// One registry entry: everything the dispatcher needs to run a source — what to ingest
/// (the delegate closes over connections, paths, and per-source config), how often, and
/// where the table's rows replicate (if anywhere). Adding a source to the agent is adding
/// one of these to the registry.
/// </summary>
public sealed class SnapshotSource
{
    /// <summary>
    /// Stable source key, recorded on <c>meta.SyncRuns</c> via the ingest delegate's merge
    /// options (e.g. <c>dms-order-lines/AAD</c>, <c>csv-jpm</c>). Unique within a registry.
    /// </summary>
    public required string Key { get; init; }

    /// <summary>
    /// The row scope this source owns, matching <see cref="SnapshotMergeOptions.SourceScope"/>.
    /// Hawta needs this declaratively (not only inside the ingest closure) to publish the v4
    /// table catalog and restore internal ownership from a compatible manifest, including for
    /// disabled sources. Null means the source owns the table's unscoped universe.
    /// </summary>
    public string? SourceScope { get; init; }

    /// <summary>
    /// Exact derivation and meaning of this source's canonical <c>_PrimaryKey</c>. Published once
    /// per table/scope in the manifest; it is deliberately not repeated on every parquet row.
    /// </summary>
    public required SourceRecordIdentityDescriptor RecordIdentity { get; init; }

    /// <summary>
    /// The table this source feeds. Sources sharing a table (e.g. one view family across
    /// eight dealers) must share the SAME definition instance — and distinguish their rows
    /// via <see cref="SnapshotMergeOptions.SourceScope"/> inside the ingest delegate.
    /// </summary>
    public required SnapshotTableDefinition Table { get; init; }

    /// <summary>How often the source is due. Independent per source — this is what makes freshness per-family honest.</summary>
    public required TimeSpan Cadence { get; init; }

    /// <summary>
    /// The hours in which this source is read less often than <see cref="Cadence"/> says, because its rows hardly
    /// ever change then. Null, the default: the cadence counts day and night.
    /// </summary>
    public SnapshotQuietHours? QuietHours { get; init; }

    /// <summary>
    /// Runs the full pull → stage → merge for this source and returns the merge result.
    /// Called under the write gate, on the dispatcher's single thread. The delegate owns
    /// source connectivity (SQL connection, file path) and its own merge options.
    ///
    /// <para>Set this, <see cref="IngestAsync"/> <b>or</b> <see cref="Fetch"/> — exactly one; the
    /// registry validates it. Reading it on a source that declared a sibling throws rather than
    /// returning null, so the mistake names itself instead of arriving as a
    /// NullReferenceException.</para>
    /// </summary>
    public Func<SnapshotSourceContext, SnapshotMergeResult> Ingest
    {
        get => ingest ?? throw new InvalidOperationException(
            $"Source '{Key}' declares {(IngestAsync is not null ? nameof(IngestAsync) : nameof(Fetch))}, " +
            "not the synchronous Ingest delegate. " +
            $"Call {nameof(RunIngestAsync)} to run a source without knowing which it uses.");
        init
        {
            // An explicit null reads as "not set", so a caller can pick a delegate in a
            // conditional expression without silently claiming to have one.
            ingest = value;
            HasSynchronousIngest = value is not null;
        }
    }

    private readonly Func<SnapshotSourceContext, SnapshotMergeResult>? ingest;

    /// <summary>
    /// The asynchronous sibling, for sources whose pull is genuinely I/O-bound and has no
    /// synchronous API — a Cosmos change-feed read is the first.
    ///
    /// <para><b>Why a sibling and not a widened <see cref="Ingest"/>.</b> That delegate is a
    /// <c>public required</c> member of a public type in a published package, invoked at thirteen
    /// sites and constructed at nineteen across three repositories, from enclosing methods that are
    /// synchronous by signature. Changing its type is a source AND binary break for every consumer
    /// compiled against an earlier release, and cascades <c>void</c> to <c>async Task</c> through a
    /// whole test suite and harness — or forces sync-over-async, which this codebase forbids
    /// elsewhere for good reason. A sibling costs one branch in the dispatcher and changes zero
    /// existing call sites.</para>
    /// </summary>
    public Func<SnapshotSourceContext, Task<SnapshotMergeResult>>? IngestAsync { get; init; }

    /// <summary>
    /// The two-phase sibling: everything external, and nothing else.
    ///
    /// <para><b>Why a third form rather than a widened one.</b> Neither existing delegate is a
    /// concurrency boundary. <see cref="RunIngestAsync"/> resolves a synchronous source INLINE, on
    /// the calling thread, before the Task exists — 53 of 54 sources in the production estate are
    /// synchronous — so a <c>Task.WhenAll</c> over it yields exactly zero parallelism. Splitting
    /// the fetch out is the only shape that puts the external wait somewhere it can overlap, and
    /// measurement says the external wait is 95.4–97.9 % of a cycle.</para>
    ///
    /// <para><b>What a fetch may do:</b> open its own source connection, run its query, and drain
    /// the result into memory. <b>What it may not do:</b> touch the store, in any way. It gets a
    /// <see cref="SnapshotSourceFetchContext"/>, which has no store on it — the restriction is the
    /// type, not a rule to remember. The <see cref="SnapshotSourceFetch"/> it returns carries a
    /// delegate the SERIAL drain runs with the store, and that delegate is where staging, hashing,
    /// merging, the run record and any source stamp happen.</para>
    ///
    /// <para>Set this, <see cref="Ingest"/> <b>or</b> <see cref="IngestAsync"/> — exactly one; the
    /// registry validates all three.</para>
    /// </summary>
    public Func<SnapshotSourceFetchContext, SnapshotSourceFetch>? Fetch { get; init; }

    /// <summary>
    /// Sources sharing this key never fetch more than
    /// <see cref="SnapshotIngestDispatcherOptions.MaxPerConcurrencyGroup"/> at a time. Null opts
    /// out and leaves the source bounded only by the degree.
    ///
    /// <para><b>This is the remote box, not the table.</b> Two sources contend when they query the
    /// same server — one dealer's 1C box, one app database — which is invisible to the engine: it
    /// never sees a connection string, and <see cref="SourceScope"/> is null for all sixteen app
    /// tables. So the host names the group. Registry order puts a dealer's four view families
    /// next to each other, which means a bare degree cap would point four concurrent aggregate
    /// queries at one dealer by construction; those boxes being slow is the premise of the whole
    /// fan-out, so making them slower is not a silent trade.</para>
    /// </summary>
    public string? ConcurrencyGroup { get; init; }

    /// <summary>
    /// Lets the read of this source go on between cycles, so that a slow remote box holds up no other work. A cycle
    /// merges the rows of a read that has ended and starts the due reads, but never waits for one. Only for a
    /// <see cref="Fetch"/> source whose table does not have to change together with the tables of other sources,
    /// because its rows arrive when its own read ends.
    ///
    /// <para>Off by default. Only <see cref="SnapshotAgentLoop.RunAsync"/> uses it, and only with
    /// <see cref="SnapshotAgentOptions.IngestDegree"/> above 1 and, when the loop has a write gate, with
    /// <see cref="SnapshotAgentOptions.KeepGate"/>. The first cycle after a start still waits for every read, so its
    /// publish is complete. A read that takes longer than 30 minutes in all is cancelled and recorded as failed; it keeps
    /// its place in the limits until it has really ended.</para>
    /// </summary>
    public bool ReadBetweenCycles { get; init; }

    /// <summary>
    /// When a merge of this source changed a row, publish in the same cycle and do not wait for
    /// <see cref="SnapshotAgentOptions.PublishCadence"/>. The main set goes first, then the scoped sets that carry
    /// the table. For a small table whose readers wait for each row. A main publish that fails is tried again in the
    /// next cycle, and a scoped one at the next publish.
    ///
    /// <para>Sets then follow each other faster, and retention counts sets, so each one lives shorter. Raise
    /// <see cref="SnapshotAgentOptions.KeepPublishes"/> and <see cref="SnapshotScopedPublish.KeepPublishes"/> so that
    /// a slow reader still finds its files. Off by default.</para>
    /// </summary>
    public bool PublishWhenChanged { get; init; }

    /// <summary>True when this source was built with the synchronous <see cref="Ingest"/> delegate.</summary>
    public bool HasSynchronousIngest { get; private set; }

    /// <summary>
    /// Runs whichever ingest delegate this source declares. The dispatcher calls this for the
    /// one-phase forms, and so should any caller that does not fan out — it is the only form that
    /// works for every source kind.
    ///
    /// <para>A two-phase source runs both halves here, back to back on the calling thread, which
    /// is exactly what it did before it was split. That is what lets every existing caller —
    /// harnesses, admin force-runs, drills, tests — keep working unchanged while the dispatcher is
    /// the only thing that overlaps anything.</para>
    /// </summary>
    public Task<SnapshotMergeResult> RunIngestAsync(SnapshotSourceContext context) =>
        IngestAsync is { } asynchronous
            ? asynchronous(context)
            : Task.FromResult(RunIngestInline(context));

    private SnapshotMergeResult RunIngestInline(SnapshotSourceContext context)
    {
        if (Fetch is not { } fetch)
            return Ingest(context);

        var fetched = fetch(new SnapshotSourceFetchContext { CancellationToken = context.CancellationToken });
        return fetched.Drain(context);
    }

    /// <summary>
    /// Non-null when this source READS a Cosmos container, naming which one. Declarative on
    /// purpose: the reader itself is closed over by the ingest delegate (the connection-string
    /// precedent), but the agent has to be able to see that a Cosmos read exists BEFORE it starts
    /// running cycles — see <see cref="CosmosSourceRead"/>.
    /// </summary>
    public CosmosSourceRead? CosmosRead { get; init; }

    /// <summary>
    /// The declarative file configuration when this is a common-path file source. It is the
    /// same instance closed over by <see cref="Ingest"/>, exposed for diagnostics and tests so
    /// callers can prove which sources use direct typed binding versus a custom projection.
    /// Null for non-file sources.
    /// </summary>
    public FileSnapshotIngestorOptions? FileIngestion { get; init; }

    /// <summary>
    /// The Cosmos families this source's TABLE feeds, or null for snapshot-only tables.
    /// Sources sharing a table must reference the SAME families list instance — the pump
    /// runs per table, and mappings resolve per-scope values (CompanyID etc.) from
    /// <see cref="DirtyRow.SourceScope"/>, never from per-source closures.
    /// Set this or <see cref="Destination"/>, not both.
    /// </summary>
    public IReadOnlyList<CosmosFamilyMapping>? Families { get; init; }

    /// <summary>
    /// Where this source's TABLE replicates when it is not Cosmos: a destination the host
    /// implements. Null for snapshot-only tables and for Cosmos tables, which set
    /// <see cref="Families"/> instead. Sources sharing a table must reference the SAME instance.
    /// </summary>
    public IReplicationDestination? Destination { get; init; }

    /// <summary>Dirty rows, or distinct aggregate keys for grouped mappings, per pump batch.</summary>
    public int ReplicationBatchSize { get; init; } = 1000;

    /// <summary>
    /// Maximum rows or aggregate groups from this table being sent at the same time. DuckDB
    /// bookkeeping remains serialized by the pump owner. Default 1 is compatibility mode.
    /// </summary>
    public int ReplicationMaxInFlightRows { get; init; } = 1;

    /// <summary>
    /// How long this table's pump may run in one cycle. When it is reached the pump admits no more
    /// rows; rows already being sent finish, and the rest wait for the next cycle. Null = no limit,
    /// which leaves only the agent's <see cref="SnapshotAgentOptions.MaxPumpBatchesPerCycle"/>. For a
    /// slow destination, so it cannot hold the cycle that every other table shares. Sources sharing
    /// a table must agree.
    /// </summary>
    public TimeSpan? ReplicationTimeLimit { get; init; }

    /// <summary>
    /// False keeps this table's pump OFF while the mappings stay wired (recon can still use
    /// them) — the migration posture for a family whose Cosmos documents the INCUMBENT still
    /// owns: pumping it would double-write. Flip per family at its cutover.
    ///
    /// <para>Sources sharing a table must agree, with one exception: when the table has a
    /// <see cref="Destination"/> and every source of the table has a <see cref="SourceScope"/>, they
    /// may differ, and then this switches only the source's own scope. The pump reads only rows whose
    /// scope belongs to a source that is on; rows of a scope that is off stay queued and are not
    /// read. That is how a destination is turned on one dealer at a time.</para>
    /// </summary>
    public bool ReplicationEnabled { get; init; } = true;

    /// <summary>
    /// False ships the source dark (roster entry exists; nothing runs). The table is still
    /// ensured, published, and rebuilt — "not enabled" must never mean "missing from the
    /// publish set", or the table would silently lose its DR seed.
    /// </summary>
    public bool Enabled { get; init; } = true;

    /// <summary>
    /// Keeps this source's table Resident at cold start even when it qualifies for deferral.
    /// Residency is deferred BY DEFAULT for every table whose sources can all answer
    /// "unchanged" without reading data (gate-wired file sources), so this is the per-source
    /// opt-out for a feed the host knows is hot: a table that changes most ticks would only
    /// pay a hydration on its first change, but pinning it skips even that one read. A pin on
    /// ANY source pins the whole table — residency is per table, and disagreement resolves to
    /// the safe state. Wrong in either direction costs bandwidth, never correctness: an
    /// unpinned hot table hydrates once and then stays resident until restart.
    /// </summary>
    public bool PinResident { get; init; }
}

/// <summary>What an ingest delegate gets to work with.</summary>
public sealed class SnapshotSourceContext
{
    public required SnapshotStore Store { get; init; }
    public required CancellationToken CancellationToken { get; init; }

    /// <summary>
    /// This cycle's file-metadata probe, or null when the host does not gate on source changes.
    /// <b>One instance per cycle</b>: it caches, so every source in a cycle sees one consistent
    /// picture of the share and no cycle inherits another cycle's view of it.
    /// </summary>
    public FileMetadataProbe? FileMetadata { get; init; }
}
