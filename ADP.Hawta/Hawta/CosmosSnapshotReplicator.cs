using System.Net;
using Microsoft.Azure.Cosmos;

namespace ShiftSoftware.ADP.Hawta;

public enum CosmosReplicationOperationKind
{
    Delete,
    Upsert,
}

/// <summary>One logical Cosmos request observed by the pump.</summary>
/// <remarks>The callback can run concurrently. Hosts that collect these metrics must be thread-safe.</remarks>
public sealed record CosmosReplicationOperationMetric(
    CosmosReplicationOperationKind Operation,
    string Family,
    string DocumentId,
    HttpStatusCode? StatusCode,
    bool Succeeded,
    bool Canceled,
    double RequestCharge,
    TimeSpan RetryAfter,
    TimeSpan Elapsed,
    string? Error);

public sealed class CosmosSnapshotReplicatorOptions
{
    public required SnapshotTableDefinition Table { get; init; }

    /// <summary>The families this table feeds (one source may fan out to several).</summary>
    public required IReadOnlyList<CosmosFamilyMapping> Families { get; init; }

    /// <summary>
    /// Dirty rows loaded per pump cycle for row mappings; distinct dirty group keys for a
    /// grouped mapping. A selected group loads all of its source rows set-wise.
    /// </summary>
    public int BatchSize { get; init; } = 1000;

    /// <summary>
    /// Maximum source rows (or aggregate groups) concurrently performing Cosmos I/O.
    /// Default 1 preserves the original remote-operation → local-stamp → next-work sequence.
    /// </summary>
    public int MaxInFlightRows { get; init; } = 1;

    /// <summary>
    /// Optional per-request metrics callback. It may run concurrently and must return
    /// quickly. Callback exceptions are ignored so observability cannot break replication.
    /// </summary>
    public Action<CosmosReplicationOperationMetric>? OnOperation { get; init; }

    /// <summary>
    /// Optional external-ownership fence. It is invoked before admitting each row, before
    /// every row-local Cosmos operation, and immediately before either successful or failed
    /// DuckDB bookkeeping. It may run concurrently and must throw when ownership is no longer
    /// valid. A thrown exception stops admission, cancels in-flight work, and is re-thrown.
    /// </summary>
    public Action? OwnershipGuard { get; init; }

    /// <summary>
    /// Dry-run: compute every intended Cosmos op and emit it to <c>meta.ReconOps</c> —
    /// nothing is pushed, nothing is stamped, the dirty state is untouched. The dual-run
    /// window's writer mode. Because nothing is stamped, a dry-run pages the ENTIRE dirty
    /// set internally (cursor on <c>_PrimaryKey</c>) and returns <c>HasMore = false</c>;
    /// draining on <c>HasMore</c> is a wet-mode protocol only.
    /// </summary>
    public bool DryRun { get; init; }

    /// <summary>
    /// Dry-run only: delete the table's previous recon ops before emitting this run's
    /// (repeated dry-runs would otherwise grow <c>meta.ReconOps</c> without bound).
    /// Disable to accumulate multiple runs side by side.
    /// </summary>
    public bool PruneReconOps { get; init; } = true;

    /// <summary>Run id for recon-op association. Null = fresh GUID per run.</summary>
    public string? RunId { get; init; }

    /// <summary>
    /// Wet mode: read dirty rows with <c>_PrimaryKey</c> strictly above this cursor, or
    /// grouped work with its normalized group key strictly above this cursor. A
    /// dispatcher draining within ONE cycle passes the previous batch's
    /// <see cref="ReplicationRunResult.LastPrimaryKey"/> so a row that FAILED is not
    /// re-read (and its attempt ledger not re-burned) five times back-to-back in the same
    /// cycle — failed rows retry on the NEXT cycle, which is what the cross-run ledger was
    /// designed for. Null = start of the key space.
    /// </summary>
    public string? AfterPrimaryKey { get; init; }
}

/// <summary>
/// The snapshot → Cosmos pump: <see cref="SnapshotReplicator"/> with the built-in Cosmos
/// destination, which maps rows through the family mappings, writes (upserts + point deletes;
/// 404 on delete = success) and records the coordinates written in each row's stamp. The
/// watermark, queue, ledger and drain rules are the shared pump's, described there.
/// Coordinate changes are handled from the old stamp: delete at the old coordinates, write
/// at the new — never both docs left alive.
/// </summary>
public sealed class CosmosSnapshotReplicator
{
    private readonly ICosmosSnapshotTransport? cosmosTransport;
    private readonly SnapshotReplicator replicator;

    /// <param name="cosmosClient">May be null for dry-run-only use.</param>
    public CosmosSnapshotReplicator(SnapshotStore store, CosmosClient? cosmosClient)
        : this(
            new SnapshotReplicationStateStore(store),
            cosmosClient is null ? null : new CosmosClientSnapshotTransport(cosmosClient))
    {
    }

    internal CosmosSnapshotReplicator(
        IReplicationStateStore store,
        ICosmosSnapshotTransport? cosmosTransport)
    {
        this.cosmosTransport = cosmosTransport;
        replicator = new SnapshotReplicator(store);
    }

    /// <summary>
    /// Drains a table's dirty queue: repeated <see cref="RunOnceAsync"/> batches, paged by
    /// primary-key cursor so a row that FAILS is not re-read (and its attempt ledger not
    /// re-burned) inside the same drain — failed rows retry on the next drain, which is what
    /// the cross-run ledger was designed for. Stops on an all-attempted-and-failed batch
    /// (systemic Cosmos failure, not per-row poison) and at <paramref name="maxBatches"/>.
    /// <para>Every caller drains through THIS method — a hand-rolled loop in a drill harness
    /// would rehearse different outage behavior than production, which is worse than no
    /// drill.</para>
    /// </summary>
    public async Task<ReplicationDrainResult> DrainAsync(
        CosmosSnapshotReplicatorOptions options,
        int maxBatches = 100,
        Action<ReplicationRunResult>? onBatch = null,
        CancellationToken cancellationToken = default)
    {
        if (maxBatches <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxBatches), "The drain batch bound must be positive.");

        return await replicator.DrainAsync(ToPumpOptions(options), maxBatches, onBatch, cancellationToken);
    }

    public async Task<ReplicationRunResult> RunOnceAsync(
        CosmosSnapshotReplicatorOptions options,
        CancellationToken cancellationToken = default) =>
        await replicator.RunOnceAsync(ToPumpOptions(options), cancellationToken);

    private SnapshotReplicatorOptions ToPumpOptions(CosmosSnapshotReplicatorOptions options)
    {
        ValidateOptions(options);

        if (!options.DryRun && cosmosTransport is null)
            throw new InvalidOperationException("A CosmosClient is required unless DryRun is set.");

        return new SnapshotReplicatorOptions
        {
            Table = options.Table,
            Destination = new CosmosReplicationDestination(
                options.Table, options.Families, cosmosTransport, options.OnOperation),
            BatchSize = options.BatchSize,
            MaxInFlightRows = options.MaxInFlightRows,
            OwnershipGuard = options.OwnershipGuard,
            DryRun = options.DryRun,
            PruneReconOps = options.PruneReconOps,
            RunId = options.RunId,
            AfterPrimaryKey = options.AfterPrimaryKey,
        };
    }

    private static void ValidateOptions(CosmosSnapshotReplicatorOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Table);
        ArgumentNullException.ThrowIfNull(options.Families);

        if (options.BatchSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(options.BatchSize), "Batch size must be positive.");
        if (options.MaxInFlightRows <= 0)
            throw new ArgumentOutOfRangeException(nameof(options.MaxInFlightRows), "Max in-flight rows must be positive.");

        CosmosReplicationDestination.ValidateFamilies(options.Table, options.Families);
    }
}
