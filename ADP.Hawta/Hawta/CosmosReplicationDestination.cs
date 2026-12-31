using System.Collections.Frozen;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.Azure.Cosmos;

namespace ShiftSoftware.ADP.Hawta;

/// <summary>
/// Cosmos as a pump destination, built from a table's family mappings. A row maps through the
/// families to its documents; the stamp (<see cref="ReplicationStamp"/>) records the coordinates and
/// hash written per family. Writes are upserts and point deletes; 404 on delete is success.
/// Coordinate changes are handled from the old stamp: delete at the old coordinates, write at the
/// new — never both documents left alive. A tombstone deletes what its stamp names and records an
/// empty stamp. A forced row is upserted even when its document is unchanged.
/// </summary>
internal sealed class CosmosReplicationDestination : IGroupedReplicationDestination
{
    private readonly IReadOnlyList<CosmosFamilyMapping> families;
    private readonly Dictionary<string, CosmosFamilyMapping> familiesByName;
    private readonly CosmosFamilyMapping? groupedFamily;
    private readonly ICosmosSnapshotTransport? transport;
    private readonly Action<CosmosReplicationOperationMetric>? onOperation;

    public CosmosReplicationDestination(
        SnapshotTableDefinition table,
        IReadOnlyList<CosmosFamilyMapping> families,
        ICosmosSnapshotTransport? transport,
        Action<CosmosReplicationOperationMetric>? onOperation = null)
    {
        ValidateFamilies(table, families);
        this.families = families;
        familiesByName = families.ToDictionary(family => family.Family, StringComparer.Ordinal);
        groupedFamily = families.SingleOrDefault(family => family.Grouping is not null);
        this.transport = transport;
        this.onOperation = onOperation;
    }

    public string Name => "Cosmos";

    public CosmosGroupProjection? Grouping => groupedFamily?.Grouping;

    public ValueTask<IReadOnlyList<ReplicationPlan>> PlanAsync(
        IReadOnlyList<DirtyRow> rows,
        ReplicationPlanContext context,
        CancellationToken cancellationToken)
    {
        if (context.DryRun)
        {
            // The dry run plans without the batch checks below and lets a mapping error surface.
            var plans = new List<ReplicationPlan>(rows.Count);
            foreach (var row in rows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                plans.Add(DryRunPlan(PlanRow(row)));
            }

            return ValueTask.FromResult<IReadOnlyList<ReplicationPlan>>(plans);
        }

        EnsureTransport();
        var work = new List<CosmosWork>(rows.Count);
        foreach (var row in rows)
        {
            try
            {
                work.Add(new CosmosWork(PlanRow(row)));
            }
            catch (Exception exception)
            {
                work.Add(new CosmosWork(
                    plan: null,
                    new InvalidOperationException(
                        $"Cosmos mapping failed for source row '{row.PrimaryKey}': {exception.Message}",
                        exception)));
            }
        }

        return ValueTask.FromResult(Resolve(work));
    }

    public ValueTask<IReadOnlyList<ReplicationPlan>> PlanGroupsAsync(
        IReadOnlyList<ReplicationGroup> groups,
        ReplicationPlanContext context,
        CancellationToken cancellationToken)
    {
        var family = groupedFamily
            ?? throw new InvalidOperationException("These Cosmos families do not group rows.");

        if (context.DryRun)
        {
            var plans = new List<ReplicationPlan>(groups.Count);
            foreach (var group in groups)
            {
                cancellationToken.ThrowIfCancellationRequested();
                plans.Add(DryRunPlan(PlanGroup(group, family)));
            }

            return ValueTask.FromResult<IReadOnlyList<ReplicationPlan>>(plans);
        }

        EnsureTransport();
        var work = new List<CosmosWork>(groups.Count);
        foreach (var group in groups)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                work.Add(new CosmosWork(PlanGroup(group, family)));
            }
            catch (Exception exception)
            {
                work.Add(new CosmosWork(
                    plan: null,
                    new InvalidOperationException(
                        $"Cosmos group mapping failed for '{group.GroupKey}': {exception.Message}",
                        exception)));
            }
        }

        return ValueTask.FromResult(Resolve(work));
    }

    public async Task<ReplicationSendResult> SendAsync(
        DirtyRow row,
        ReplicationPlan plan,
        ReplicationSendContext context,
        CancellationToken cancellationToken)
    {
        var send = (CosmosSend)plan.Payload!;
        var rowPlan = send.Plan;
        int upserted = 0, deleted = 0, throttled = 0;
        var remoteStarted = false;
        double requestCharge = 0;
        TimeSpan retryAfter = default, cosmosTime = default;

        try
        {
            // Operation order is row-local and strict: old/tombstoned coordinates first,
            // then current documents. A partial failure is safe to retry because every
            // operation is an idempotent point operation.
            foreach (var (family, coordinates) in rowPlan.Deletes)
            {
                var container = send.Containers[new CosmosContainerKey(family.Database, family.Container)];
                var attempt = await SendOperationAsync(
                    CosmosReplicationOperationKind.Delete,
                    family,
                    coordinates.Id,
                    container,
                    token => container.DeleteAsync(
                        coordinates.Id,
                        coordinates.PartitionKey.Select(FromJson).ToList(),
                        token),
                    token => container.DeleteAloneAsync(
                        coordinates.Id,
                        coordinates.PartitionKey.Select(FromJson).ToList(),
                        token));
                if (attempt.Failure is not null)
                    return Failed(attempt.Failure, attempt.Throttled);
                deleted++;
            }

            foreach (var (family, document) in rowPlan.Upserts)
            {
                var container = send.Containers[new CosmosContainerKey(family.Database, family.Container)];
                var attempt = await SendOperationAsync(
                    CosmosReplicationOperationKind.Upsert,
                    family,
                    document.Id,
                    container,
                    token => container.UpsertAsync(document, token),
                    token => container.UpsertAloneAsync(document, token));
                if (attempt.Failure is not null)
                    return Failed(attempt.Failure, attempt.Throttled);
                upserted++;
            }

            return ReplicationSendResult.Sent(rowPlan.NewStampJson, Tally(), remoteStarted);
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
            return Failed(exception, throttledFailure: false);
        }

        // In the client's bulk mode rows share a request, and one row that the service does not accept
        // (a delete whose id has a '/', for example) makes it refuse them all. So a refused row is sent
        // once more, in a request of its own: then only the bad row fails.
        async Task<OperationAttempt> SendOperationAsync(
            CosmosReplicationOperationKind operation,
            CosmosFamilyMapping family,
            string documentId,
            ICosmosSnapshotContainer container,
            Func<CancellationToken, Task<CosmosTransportResponse>> execute,
            Func<CancellationToken, Task<CosmosTransportResponse>> executeAlone)
        {
            var attempt = await ExecuteAsync(execute);
            return attempt.Refused && container.SharesRequests
                ? await ExecuteAsync(executeAlone)
                : attempt;

            async Task<OperationAttempt> ExecuteAsync(Func<CancellationToken, Task<CosmosTransportResponse>> request)
            {
                cancellationToken.ThrowIfCancellationRequested();
                context.EnsureOwnership();
                var result = await ExecuteOperationAsync(operation, family, documentId, request, cancellationToken);
                Accumulate(result);
                return result;
            }
        }

        void Accumulate(OperationAttempt attempt)
        {
            remoteStarted |= attempt.RemoteStarted;
            requestCharge += attempt.RequestCharge;
            if (attempt.Throttled) throttled++;
            retryAfter += attempt.RetryAfter;
            cosmosTime += attempt.Elapsed;
        }

        ReplicationSendTally Tally() =>
            new(upserted, deleted, requestCharge, throttled, retryAfter, cosmosTime);

        // Only a 429 is the service's fault for Cosmos: it is backpressure, never per-row poison.
        ReplicationSendResult Failed(Exception failure, bool throttledFailure) =>
            ReplicationSendResult.Failed(
                SnapshotReplicator.ErrorText(failure),
                throttledFailure ? ReplicationFault.Service : ReplicationFault.Row,
                remoteStarted,
                Tally());
    }

    /// <summary>
    /// The checks on a table's family list, run before anything is read. The messages and parameter
    /// name are the ones <see cref="CosmosSnapshotReplicator"/> has always thrown.
    /// </summary>
    internal static void ValidateFamilies(SnapshotTableDefinition table, IReadOnlyList<CosmosFamilyMapping> families)
    {
        foreach (var family in families)
        {
            if ((family.Map is null) == (family.Grouping is null))
            {
                throw new ArgumentException(
                    $"Cosmos family '{family.Family}' must configure exactly one of Map or Grouping.",
                    "options");
            }
        }

        var grouped = families.Where(family => family.Grouping is not null).ToList();
        if (grouped.Count > 0)
        {
            if (families.Count != 1)
                throw new ArgumentException(
                    "A grouped table currently maps to exactly one Cosmos family.", "options");
            if (grouped[0].Predicate is not null)
                throw new ArgumentException(
                    "Grouped families express exclusion by returning null from their typed reducer; Predicate is row-oriented.",
                    "options");
            if (!ReferenceEquals(grouped[0].Grouping!.Table, table))
                throw new ArgumentException(
                    $"Grouped family '{grouped[0].Family}' was declared for table " +
                    $"'{grouped[0].Grouping!.Table.Name}', not '{table.Name}'.",
                    "options");
        }

        var duplicateFamily = families
            .GroupBy(family => family.Family, StringComparer.Ordinal)
            .FirstOrDefault(group => group.Count() > 1);
        if (duplicateFamily is not null)
        {
            throw new ArgumentException(
                $"Cosmos family '{duplicateFamily.Key}' is declared more than once for table '{table.Name}'.",
                "options");
        }
    }

    private void EnsureTransport()
    {
        if (transport is null)
            throw new InvalidOperationException("A CosmosClient is required unless DryRun is set.");
    }

    // ---- Planning ---------------------------------------------------------------------------

    private sealed record RowPlan(
        List<(CosmosFamilyMapping Family, ReplicationStamp.StampCoordinates Coordinates)> Deletes,
        List<(CosmosFamilyMapping Family, CosmosDocument Document)> Upserts,
        bool IsExcluded,
        string? NewStampJson);

    private sealed class CosmosWork(RowPlan? plan, Exception? preflightFailure = null)
    {
        public RowPlan? Plan { get; } = plan;
        public Exception? PreflightFailure { get; set; } = preflightFailure;
    }

    private sealed record CosmosSend(
        RowPlan Plan,
        FrozenDictionary<CosmosContainerKey, ICosmosSnapshotContainer> Containers);

    private RowPlan PlanRow(DirtyRow row)
    {
        var oldStamp = ReplicationStamp.Parse(row.ReplicationStamp);

        if (row.Deleted)
        {
            // Tombstone: point-delete everything the stamp says exists. Never replicated
            // (empty stamp) = nothing to delete — the tombstone completes trivially.
            var tombstoneDeletes = oldStamp.Families
                .Where(pair => familiesByName.ContainsKey(pair.Key))
                .Select(pair => (familiesByName[pair.Key], pair.Value))
                .ToList();

            return new RowPlan(tombstoneDeletes, [], IsExcluded: false,
                NewStampJson: new ReplicationStamp().ToJson());
        }

        var matched = families
            .Where(f => f.Predicate?.Invoke(row) != false)
            .Select(f =>
            {
                var document = f.Map!(row);
                return (Family: f, Document: document, DocumentHash: CosmosDocHash.Compute(document));
            })
            .ToList();

        var newStamp = new ReplicationStamp();
        foreach (var (family, document, documentHash) in matched)
            newStamp.Families[family.Family] = ReplicationStamp.ToCoordinates(document, documentHash);

        // Old coordinates that no longer exist (family no longer matches) or that moved
        // (id/PK changed) get deleted; current documents get upserted.
        var deletes = new List<(CosmosFamilyMapping, ReplicationStamp.StampCoordinates)>();
        foreach (var (familyName, oldCoordinates) in oldStamp.Families)
        {
            if (!familiesByName.TryGetValue(familyName, out var family))
                continue;

            var current = matched.FirstOrDefault(m => m.Family.Family == familyName);
            if (current.Family is null || !ReplicationStamp.CoordinatesEqual(oldCoordinates, current.Document))
                deletes.Add((family, oldCoordinates));
        }

        // A forced row is written even when the stored stamp says the document is unchanged.
        var upserts = matched
            .Where(current =>
                row.Forced
                || !oldStamp.Families.TryGetValue(current.Family.Family, out var previous)
                || !ReplicationStamp.DocumentEqual(previous, current.Document, current.DocumentHash))
            .Select(current => (current.Family, current.Document))
            .ToList();
        foreach (var (_, document) in upserts)
            CosmosDocumentId.EnsureAllowed(document.Id);

        return new RowPlan(deletes, upserts, IsExcluded: matched.Count == 0, newStamp.ToJson());
    }

    private static RowPlan PlanGroup(ReplicationGroup group, CosmosFamilyMapping family)
    {
        var grouping = family.Grouping!;
        foreach (var sourceRow in group.Rows)
        {
            if (!string.Equals(grouping.StorageKey(sourceRow.Row), group.GroupKey, StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    $"Typed group key disagrees with DuckDB for source row '{sourceRow.Row.PrimaryKey}'.");
            }
        }

        var latestState = group.Rows
            .Where(item => item.Row.ReplicatedAt is not null)
            .OrderByDescending(item => item.Row.ReplicatedAt)
            .Select(item => ReplicationStamp.Parse(item.Row.ReplicationStamp))
            .FirstOrDefault()
            ?? new ReplicationStamp();
        latestState.Families.TryGetValue(family.Family, out var oldCoordinates);

        var document = grouping.Project(group.LiveRows);
        if (document is null)
        {
            var deletes = oldCoordinates is null
                ? new List<(CosmosFamilyMapping, ReplicationStamp.StampCoordinates)>()
                : [(family, oldCoordinates)];
            return new RowPlan(
                deletes,
                [],
                IsExcluded: oldCoordinates is null,
                NewStampJson: new ReplicationStamp().ToJson());
        }

        var forced = group.Rows.Any(item => item.Dirty && item.Row.Forced);
        var documentHash = CosmosDocHash.Compute(document);
        var newStamp = new ReplicationStamp();
        newStamp.Families[family.Family] = ReplicationStamp.ToCoordinates(document, documentHash);
        var deletesForMove = oldCoordinates is not null
                             && !ReplicationStamp.CoordinatesEqual(oldCoordinates, document)
            ? new List<(CosmosFamilyMapping, ReplicationStamp.StampCoordinates)> { (family, oldCoordinates) }
            : [];
        var upserts = forced
                      || oldCoordinates is null
                      || !ReplicationStamp.DocumentEqual(oldCoordinates, document, documentHash)
            ? new List<(CosmosFamilyMapping, CosmosDocument)> { (family, document) }
            : [];
        if (upserts.Count > 0)
            CosmosDocumentId.EnsureAllowed(document.Id);

        return new RowPlan(deletesForMove, upserts, IsExcluded: false, newStamp.ToJson());
    }

    /// <summary>
    /// The dry run's plan: the intended operations as recon ops, in the order and with the values
    /// <c>meta.ReconOps</c> has always held for Cosmos.
    /// </summary>
    private static ReplicationPlan DryRunPlan(RowPlan plan)
    {
        var deletes = plan.Deletes
            .Select(item => new ReplicationIntent(
                item.Family.Family,
                "Delete",
                item.Coordinates.Id,
                JoinPartitionKey(item.Coordinates.PartitionKey.Select(element => element.ToString()))))
            .ToList();
        var writes = plan.Upserts
            .Select(item => new ReplicationIntent(
                item.Family.Family,
                "Upsert",
                item.Document.Id,
                JoinPartitionKey(item.Document.PartitionKey.Select(value => value?.ToString())),
                CosmosDocHash.Compute(item.Document)))
            .ToList();

        return deletes.Count == 0 && writes.Count == 0
            ? ReplicationPlan.Done(plan.NewStampJson, plan.IsExcluded)
            : ReplicationPlan.Send(payload: null, writes, deletes, plan.IsExcluded);
    }

    // ---- Batch checks before anything is sent ----------------------------------------------

    private sealed record DestinationCoordinate(
        string Database,
        string Container,
        string Id,
        string PartitionKey);

    private IReadOnlyList<ReplicationPlan> Resolve(List<CosmosWork> work)
    {
        // A physical destination coordinate may be touched by only one operation in this
        // materialized batch. This includes delete-vs-upsert conflicts. Every implicated
        // row fails closed before any of its remote operations start; independent rows can
        // still make progress.
        var coordinateOwners = new Dictionary<DestinationCoordinate, List<int>>();
        for (var index = 0; index < work.Count; index++)
        {
            var plan = work[index].Plan;
            if (plan is null)
                continue;

            IReadOnlyList<DestinationCoordinate> coordinates;
            try
            {
                coordinates = EnumerateCoordinates(plan).ToList();
            }
            catch (Exception exception)
            {
                work[index].PreflightFailure = new InvalidOperationException(
                    "A mapped Cosmos coordinate could not be validated. The row was not submitted remotely: " +
                    exception.Message,
                    exception);
                continue;
            }

            foreach (var coordinate in coordinates)
            {
                if (!coordinateOwners.TryGetValue(coordinate, out var owners))
                {
                    owners = [];
                    coordinateOwners.Add(coordinate, owners);
                }
                owners.Add(index);
            }
        }

        foreach (var owners in coordinateOwners.Values.Where(owners => owners.Count > 1))
        {
            foreach (var index in owners.Distinct())
            {
                work[index].PreflightFailure ??= new InvalidOperationException(
                    "A Cosmos destination coordinate is produced by more than one operation in this batch. " +
                    "The implicated row was not submitted remotely.");
            }
        }

        var containerKeys = work
            .Where(item => item.PreflightFailure is null && item.Plan is not null)
            .SelectMany(item => EnumerateContainerKeys(item.Plan!))
            .Distinct()
            .ToList();
        var resolved = new Dictionary<CosmosContainerKey, ICosmosSnapshotContainer>();

        foreach (var key in containerKeys)
        {
            try
            {
                resolved.Add(key, transport!.GetContainer(key.Database, key.Container));
            }
            catch (Exception exception)
            {
                foreach (var item in work.Where(item =>
                             item.PreflightFailure is null
                             && item.Plan is not null
                             && EnumerateContainerKeys(item.Plan).Contains(key)))
                {
                    item.PreflightFailure = new InvalidOperationException(
                        "A Cosmos container handle could not be resolved. The row was not submitted remotely: " +
                        exception.Message,
                        exception);
                }
            }
        }

        var containers = resolved.ToFrozenDictionary();
        var plans = new List<ReplicationPlan>(work.Count);
        foreach (var item in work)
        {
            if (item.PreflightFailure is not null)
            {
                plans.Add(ReplicationPlan.Fail(item.PreflightFailure.Message));
                continue;
            }

            var plan = item.Plan!;
            plans.Add(plan.Deletes.Count == 0 && plan.Upserts.Count == 0
                ? ReplicationPlan.Done(plan.NewStampJson, plan.IsExcluded)
                : ReplicationPlan.Send(new CosmosSend(plan, containers), excluded: plan.IsExcluded));
        }

        return plans;
    }

    private static IEnumerable<CosmosContainerKey> EnumerateContainerKeys(RowPlan plan) =>
        plan.Deletes.Select(item => item.Family)
            .Concat(plan.Upserts.Select(item => item.Family))
            .Select(family => new CosmosContainerKey(family.Database, family.Container));

    private static IEnumerable<DestinationCoordinate> EnumerateCoordinates(RowPlan plan)
    {
        foreach (var (family, coordinates) in plan.Deletes)
        {
            yield return new DestinationCoordinate(
                family.Database,
                family.Container,
                coordinates.Id,
                PartitionKeyFingerprint(coordinates.PartitionKey.Select(FromJson)));
        }

        foreach (var (family, document) in plan.Upserts)
        {
            yield return new DestinationCoordinate(
                family.Database,
                family.Container,
                document.Id,
                PartitionKeyFingerprint(document.PartitionKey));
        }
    }

    private static string PartitionKeyFingerprint(IEnumerable<object?> levels) =>
        string.Join("|", levels.Select(level => level switch
        {
            null => "z:",
            string value => "s:" + JsonSerializer.Serialize(value),
            bool value => value ? "b:1" : "b:0",
            _ => "n:" + Convert.ToDouble(level, CultureInfo.InvariantCulture)
                .ToString("R", CultureInfo.InvariantCulture),
        }));

    // ---- Sending ------------------------------------------------------------------------------

    private sealed record OperationAttempt(
        Exception? Failure,
        bool RemoteStarted,
        double RequestCharge,
        bool Throttled,
        TimeSpan RetryAfter,
        TimeSpan Elapsed,
        bool Refused = false);

    private async Task<OperationAttempt> ExecuteOperationAsync(
        CosmosReplicationOperationKind operation,
        CosmosFamilyMapping family,
        string documentId,
        Func<CancellationToken, Task<CosmosTransportResponse>> execute,
        CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        CosmosTransportResponse response;
        try
        {
            response = await execute(cancellationToken);
        }
        catch (OperationCanceledException exception) when (cancellationToken.IsCancellationRequested)
        {
            var elapsed = Stopwatch.GetElapsedTime(started);
            EmitMetric(new CosmosReplicationOperationMetric(
                operation, family.Family, documentId, null, Succeeded: false, Canceled: true,
                0, default, elapsed, exception.Message));
            throw;
        }
        catch (Exception exception)
        {
            var elapsed = Stopwatch.GetElapsedTime(started);
            var cosmosException = exception as CosmosException;
            var statusCode = cosmosException?.StatusCode;
            var charge = cosmosException?.RequestCharge ?? 0;
            var retry = cosmosException?.RetryAfter ?? default;
            EmitMetric(new CosmosReplicationOperationMetric(
                operation, family.Family, documentId, statusCode, Succeeded: false, Canceled: false,
                charge, retry, elapsed, exception.Message));
            return new OperationAttempt(
                exception,
                RemoteStarted: exception is not CosmosRequestPreparationException,
                charge,
                statusCode == HttpStatusCode.TooManyRequests,
                retry,
                elapsed,
                Refused: statusCode == HttpStatusCode.BadRequest);
        }

        var operationElapsed = Stopwatch.GetElapsedTime(started);
        var accepted = response.IsSuccessStatusCode
                       || operation == CosmosReplicationOperationKind.Delete
                       && response.StatusCode == HttpStatusCode.NotFound;
        Exception? failure = accepted
            ? null
            : new InvalidOperationException(
                $"{operation} {family.Family}/{documentId} failed: " +
                $"{response.StatusCode} {response.ErrorMessage}");

        EmitMetric(new CosmosReplicationOperationMetric(
            operation,
            family.Family,
            documentId,
            response.StatusCode,
            accepted,
            Canceled: false,
            response.RequestCharge,
            response.RetryAfter ?? default,
            operationElapsed,
            failure?.Message));

        return new OperationAttempt(
            failure,
            RemoteStarted: true,
            response.RequestCharge,
            response.StatusCode == HttpStatusCode.TooManyRequests,
            response.RetryAfter ?? default,
            operationElapsed,
            Refused: response.StatusCode == HttpStatusCode.BadRequest);
    }

    private void EmitMetric(CosmosReplicationOperationMetric metric)
    {
        try
        {
            onOperation?.Invoke(metric);
        }
        catch
        {
            // Metrics must never change replication behavior.
        }
    }

    private static string JoinPartitionKey(IEnumerable<string?> levels) => string.Join("|", levels);

    private static object? FromJson(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString()!,
        JsonValueKind.Number => element.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null => null,
        _ => element.GetRawText(),
    };
}
