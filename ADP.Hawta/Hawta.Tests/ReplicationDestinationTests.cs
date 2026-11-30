using System.Collections.Concurrent;
using System.Net;
using Xunit;

namespace ShiftSoftware.ADP.Hawta.Tests;

/// <summary>
/// The pump with a destination other than Cosmos: what each plan records, whose fault a failure
/// is, the stamp kept on a tombstone, the time limit, the per-scope switch, forced passes, the dry
/// run, and the agent loop pumping such a table.
/// </summary>
public sealed class ReplicationDestinationTests : IDisposable
{
    private readonly TestSnapshot snapshot = new();

    public void Dispose() => snapshot.Dispose();

    /// <summary>A destination whose decisions come from the test. Sends are recorded in order.</summary>
    private sealed class ScriptedDestination : IReplicationDestination
    {
        public Func<DirtyRow, ReplicationPlan> Plan { get; init; } =
            row => ReplicationPlan.Send(row.PrimaryKey);

        public Func<DirtyRow, ReplicationSendResult> Send { get; init; } =
            row => ReplicationSendResult.Sent(StampOf(row), new ReplicationSendTally(Writes: 1));

        public Action? OnSend { get; init; }
        public IReadOnlyList<ReplicationForcedPass> Passes { get; set; } = [];
        public ConcurrentQueue<DirtyRow> Planned { get; } = new();
        public ConcurrentQueue<DirtyRow> SentRows { get; } = new();

        public string Name => "Scripted";

        public ValueTask<IReadOnlyList<ReplicationPlan>> PlanAsync(
            IReadOnlyList<DirtyRow> rows, ReplicationPlanContext context, CancellationToken cancellationToken)
        {
            foreach (var row in rows)
                Planned.Enqueue(row);
            return ValueTask.FromResult<IReadOnlyList<ReplicationPlan>>(rows.Select(Plan).ToList());
        }

        public Task<ReplicationSendResult> SendAsync(
            DirtyRow row, ReplicationPlan plan, ReplicationSendContext context, CancellationToken cancellationToken)
        {
            context.EnsureOwnership();
            OnSend?.Invoke();
            SentRows.Enqueue(row);
            return Task.FromResult(Send(row));
        }

        public IReadOnlyList<ReplicationForcedPass> ForcedPasses(DateTimeOffset now) => Passes;
    }

    /// <summary>A clock whose time moves only when a test moves it.</summary>
    private sealed class SteppedClock : TimeProvider
    {
        private long ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref ticks);
        public void Advance(TimeSpan by) => Interlocked.Add(ref ticks, by.Ticks);
    }

    private static string StampOf(DirtyRow row) => $"sent:{row.Values["Code"]}";

    private SnapshotReplicatorOptions Options(
        IReplicationDestination destination,
        int batchSize = 1000,
        TimeSpan? timeLimit = null,
        TimeProvider? clock = null,
        IReadOnlyCollection<string>? scopes = null,
        bool dryRun = false) => new()
    {
        Table = snapshot.Table,
        Destination = destination,
        BatchSize = batchSize,
        TimeLimit = timeLimit,
        TimeProvider = clock ?? TimeProvider.System,
        Scopes = scopes,
        DryRun = dryRun,
    };

    private Task<ReplicationDrainResult> Drain(SnapshotReplicatorOptions options) =>
        new SnapshotReplicator(snapshot.Store).DrainAsync(
            options, cancellationToken: TestContext.Current.CancellationToken);

    private string? Stamp(string key) => snapshot.ScalarOrNull(
        "SELECT \"_ReplicationStamp\" FROM data.\"Widget\" WHERE \"_PrimaryKey\" = ?", key) as string;

    private int Attempts(string key) => snapshot.Scalar<int>(
        "SELECT \"_ReplicationAttempts\" FROM data.\"Widget\" WHERE \"_PrimaryKey\" = ?", key);

    private string? Error(string key) => snapshot.ScalarOrNull(
        "SELECT \"_ReplicationError\" FROM data.\"Widget\" WHERE \"_PrimaryKey\" = ?", key) as string;

    private List<string> DirtyKeys(IReadOnlyCollection<string>? scopes = null) =>
        snapshot.Store.ReadDirtyRows(snapshot.Table, null, 1000, scopes).Select(row => row.PrimaryKey).ToList();

    // The same key always has the same values, so merging a subset again changes nothing.
    private static IEnumerable<(string, string, int)> Rows(params string[] keys) =>
        keys.Select(key => (key, $"code-{key}", 1));

    [Fact]
    public async Task EachKindOfPlan_RecordsWhatItSays()
    {
        snapshot.Merge(Rows("K1", "K2", "K3", "K4"));
        var destination = new ScriptedDestination
        {
            Plan = row => row.PrimaryKey switch
            {
                "K1" => ReplicationPlan.Send(payload: "post"),
                "K2" => ReplicationPlan.Done("kept"),
                "K3" => ReplicationPlan.Hold("waiting for an operator"),
                _ => ReplicationPlan.Fail("the service refuses this row"),
            },
        };

        var drain = await Drain(Options(destination));

        Assert.Equal(["K1"], destination.SentRows.Select(row => row.PrimaryKey));
        Assert.Equal("sent:code-K1", Stamp("K1"));
        Assert.Equal("kept", Stamp("K2"));

        // Held: nothing recorded at all. Failed: one attempt and the error.
        Assert.Null(Stamp("K3"));
        Assert.Equal(0, Attempts("K3"));
        Assert.Null(Error("K3"));
        Assert.Equal(1, Attempts("K4"));
        Assert.Equal("the service refuses this row", Error("K4"));
        Assert.Equal(["K3", "K4"], DirtyKeys());

        Assert.Equal((4, 1, 1, 1, 1), (drain.RowsRead, drain.Upserted, drain.Failed, drain.Held, drain.RemoteAttemptedRows));
        Assert.Equal(ReplicationDrainStop.RetryPending, drain.Stopped);
    }

    [Fact]
    public async Task AServiceFault_CostsNoAttempt_ButARowFaultDoes()
    {
        snapshot.Merge(Rows("K1", "K2", "K3"));
        var destination = new ScriptedDestination
        {
            Send = row => row.PrimaryKey switch
            {
                "K1" => ReplicationSendResult.Failed("timed out", ReplicationFault.Service),
                "K2" => ReplicationSendResult.Failed("payload rejected", ReplicationFault.Row),
                _ => ReplicationSendResult.Sent(StampOf(row)),
            },
        };

        // Twice the attempt limit: the row at fault parks, the one the service failed never does.
        for (var drain = 0; drain < SnapshotStore.MaxReplicationAttempts * 2; drain++)
            await Drain(Options(destination));

        Assert.Equal(0, Attempts("K1"));
        Assert.Equal("timed out", Error("K1"));
        Assert.Equal(SnapshotStore.MaxReplicationAttempts, Attempts("K2"));
        Assert.Equal(["K1"], DirtyKeys());
        Assert.Equal(1L, snapshot.Store.CountDeadLetteredRows(snapshot.Table));
    }

    [Fact]
    public async Task ARowTheDestinationCannotPlan_IsParked_WhileTheOthersGoThrough()
    {
        snapshot.Merge(Rows("K1", "K2", "K3"));
        var destination = new ScriptedDestination
        {
            Plan = row => row.PrimaryKey == "K2"
                ? throw new FormatException("unexpected value")
                : ReplicationPlan.Send(null),
        };

        // Beside rows that plan, the bad row is identified: it uses an attempt, and the others go.
        await Drain(Options(destination));
        Assert.Equal(["K1", "K3"], destination.SentRows.Select(row => row.PrimaryKey));
        Assert.Equal(1, Attempts("K2"));
        Assert.Equal("Scripted could not plan row 'K2': unexpected value", Error("K2"));

        // Alone in the queue it cannot be told from a failing destination: no attempt is used.
        await Drain(Options(destination));
        Assert.Equal(1, Attempts("K2"));

        // Every later batch that also holds rows that plan charges it again, until it is parked.
        var keys = new List<string> { "K1", "K2", "K3" };
        for (var next = 4; next < 4 + SnapshotStore.MaxReplicationAttempts - 1; next++)
        {
            keys.Add($"K{next}");
            snapshot.Merge(Rows([.. keys]));
            await Drain(Options(destination));
        }

        Assert.Equal(SnapshotStore.MaxReplicationAttempts, Attempts("K2"));
        Assert.Equal(["K1", "K3", "K4", "K5", "K6", "K7"], destination.SentRows.Select(row => row.PrimaryKey));
        Assert.Empty(DirtyKeys());
        Assert.Equal(1L, snapshot.Store.CountDeadLetteredRows(snapshot.Table));
    }

    [Fact]
    public async Task ADestinationThatCannotPlanAnyRow_ChargesNoRow_AndTheErrorGoesOn()
    {
        snapshot.Merge(Rows("K1", "K2"));
        var destination = new ScriptedDestination { Plan = _ => throw new IOException("archive unreadable") };

        var exception = await Assert.ThrowsAsync<ReplicationDestinationFailedException>(() => Drain(Options(destination)));

        Assert.Equal("archive unreadable", Assert.IsType<IOException>(exception.InnerException).Message);
        Assert.Equal(["K1", "K2"], DirtyKeys());
        Assert.All(DirtyKeys(), key => Assert.Equal(0, Attempts(key)));
    }

    [Fact]
    public async Task AnExceptionWithABlankMessage_IsStillRecorded()
    {
        snapshot.Merge(Rows("K1", "K2"));
        var destination = new ScriptedDestination
        {
            Send = row => row.PrimaryKey == "K1"
                ? throw new BlankException()
                : ReplicationSendResult.Sent(StampOf(row)),
        };

        await Drain(Options(destination));

        Assert.Equal(typeof(BlankException).FullName, Error("K1"));
        Assert.Equal(1, Attempts("K1"));
        Assert.Equal("sent:code-K2", Stamp("K2"));
    }

    private sealed class BlankException() : Exception(" ");

    [Fact]
    public async Task TheDestinationOwnsTheStamp_AndMayKeepItOnATombstone()
    {
        snapshot.Merge(Rows("K1", "K2"));
        var destination = new ScriptedDestination
        {
            // A tombstone sends nothing and keeps what was sent, so a row that comes back
            // unchanged can be recognised.
            Plan = row => row.Deleted
                ? ReplicationPlan.Done(row.ReplicationStamp)
                : ReplicationPlan.Send(payload: null),
        };
        await Drain(Options(destination));

        snapshot.Merge(Rows("K2"));   // K1 disappears at the source
        var drain = await Drain(Options(destination));

        Assert.Equal((1, 0), (drain.RowsRead, drain.RemoteAttemptedRows));
        Assert.Equal(2, destination.SentRows.Count);
        Assert.Equal("sent:code-K1", Stamp("K1"));
        Assert.Empty(DirtyKeys());
        Assert.True(snapshot.Scalar<bool>("SELECT \"_Deleted\" FROM data.\"Widget\" WHERE \"_PrimaryKey\" = 'K1'"));
    }

    [Fact]
    public async Task TheTimeLimit_StopsAdmitting_AndLeavesTheRestQueuedUntouched()
    {
        snapshot.Merge(Rows("K01", "K02", "K03", "K04", "K05", "K06", "K07"));
        var clock = new SteppedClock();
        var destination = new ScriptedDestination { OnSend = () => clock.Advance(TimeSpan.FromSeconds(1)) };

        var first = await Drain(Options(destination, batchSize: 4, timeLimit: TimeSpan.FromSeconds(3), clock: clock));

        // Three sends fill the limit; K04 was read in the same batch but never started.
        Assert.Equal(["K01", "K02", "K03"], destination.SentRows.Select(row => row.PrimaryKey));
        Assert.Equal(ReplicationDrainStop.TimeLimit, first.Stopped);
        Assert.False(first.Drained);
        Assert.Equal((1, 4, 3, 1), (first.Batches, first.RowsRead, first.Upserted, first.Postponed));
        Assert.Equal(["K04", "K05", "K06", "K07"], DirtyKeys());
        Assert.All(DirtyKeys(), key => Assert.Equal(0, Attempts(key)));

        // The next drain has a fresh limit and goes on from the first queued row.
        var second = await Drain(Options(destination, batchSize: 4, timeLimit: TimeSpan.FromSeconds(3), clock: clock));
        Assert.Equal(["K01", "K02", "K03", "K04", "K05", "K06"], destination.SentRows.Select(row => row.PrimaryKey));
        Assert.Equal(ReplicationDrainStop.TimeLimit, second.Stopped);

        var third = await Drain(Options(destination, batchSize: 4, timeLimit: TimeSpan.FromSeconds(3), clock: clock));
        Assert.Equal(ReplicationDrainStop.QueueEmpty, third.Stopped);
        Assert.Empty(DirtyKeys());
    }

    [Fact]
    public async Task TheScopeFilter_ReadsOnlyTheScopesSwitchedOn()
    {
        snapshot.Merge([("A1", "a", 1), ("A2", "b", 2)], scope: "A");
        snapshot.Merge([("B1", "c", 3)], scope: "B");
        var destination = new ScriptedDestination();

        var drain = await Drain(Options(destination, scopes: ["A"]));

        Assert.Equal(["A1", "A2"], destination.Planned.Select(row => row.PrimaryKey));
        Assert.Equal(ReplicationDrainStop.QueueEmpty, drain.Stopped);
        Assert.True(drain.Drained);
        Assert.Equal(["B1"], DirtyKeys());
        Assert.Equal(0, Attempts("B1"));
        Assert.Empty(DirtyKeys(scopes: []));
    }

    [Fact]
    public async Task AForcedPass_SendsUnchangedRowsOnce_AndKeepsTheirStamps()
    {
        snapshot.Merge([("A1", "a", 1), ("A2", "b", 2)], scope: "A");
        snapshot.Merge([("B1", "c", 3)], scope: "B");
        var destination = new ScriptedDestination
        {
            // Sends only what changed since the stamp, unless the row is forced.
            Plan = row => row.Forced || row.ReplicationStamp != StampOf(row)
                ? ReplicationPlan.Send(row.ReplicationStamp)
                : ReplicationPlan.Done(row.ReplicationStamp),
        };
        await Drain(Options(destination));

        // Every row was last sent before the window starts; anything sent from now on is after it.
        snapshot.Store.Execute("UPDATE data.\"Widget\" SET \"_ReplicatedAt\" = TIMESTAMP '2026-01-01 00:00:00'");
        var since = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);

        Assert.Equal(2, snapshot.Store.ForceReplication(snapshot.Table, "A", since));
        var queued = snapshot.Store.ReadDirtyRows(snapshot.Table, null, 1000);
        Assert.Equal(["A1", "A2"], queued.Select(row => row.PrimaryKey));
        Assert.All(queued, row =>
        {
            Assert.True(row.Forced);
            Assert.Equal(StampOf(row), row.ReplicationStamp);   // the stamp is kept
        });

        // A change at the source does not end the pass: the row is still forced until it is sent.
        snapshot.Merge([("A1", "a2", 1), ("A2", "b", 2)], scope: "A");
        Assert.True(snapshot.Store.ReadDirtyRows(snapshot.Table, null, 1000).All(row => row.Forced));

        var drain = await Drain(Options(destination));
        Assert.Equal(2, drain.Upserted);
        Assert.Empty(DirtyKeys());

        // Sent rows are no longer forced, even when queued again by hand.
        snapshot.Store.Execute("UPDATE data.\"Widget\" SET \"_LastReplicationDate\" = NULL WHERE \"_PrimaryKey\" = 'A1'");
        Assert.False(Assert.Single(snapshot.Store.ReadDirtyRows(snapshot.Table, null, 1000)).Forced);
        await Drain(Options(destination));

        // Asking again for the same window marks nothing: those rows were sent since. A pass
        // over every scope still finds B1, which was not.
        Assert.Equal(0, snapshot.Store.ForceReplication(snapshot.Table, "A", since));
        Assert.Equal(1, snapshot.Store.ForceReplication(snapshot.Table, sourceScope: null, since));
        Assert.Equal(["B1"], DirtyKeys());
    }

    [Fact]
    public async Task AForcedPass_QueuesRowsWhoseSourceDatesAreOlderThanAnyMark()
    {
        // Production has rows stamped with a source date of year 1. A forced pass must queue them
        // like any other row, and the pump must settle them.
        snapshot.Merge(Rows("K1"));
        var destination = new ScriptedDestination
        {
            Plan = row => row.Forced ? ReplicationPlan.Send(null) : ReplicationPlan.Done(row.ReplicationStamp),
        };
        await Drain(Options(destination));
        snapshot.Store.Execute(
            """
            UPDATE data."Widget"
            SET "_ReplicationModified" = TIMESTAMP '0001-01-01 00:00:00',
                "_LastReplicationDate" = TIMESTAMP '0001-01-01 00:00:00',
                "_ReplicatedAt" = TIMESTAMP '2026-01-01 00:00:00'
            """);
        Assert.Empty(DirtyKeys());

        Assert.Equal(1, snapshot.Store.ForceReplication(snapshot.Table, sourceScope: null, new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc)));
        Assert.True(Assert.Single(snapshot.Store.ReadDirtyRows(snapshot.Table, null, 1000)).Forced);

        var drain = await Drain(Options(destination));

        Assert.Equal((1, 1, ReplicationDrainStop.QueueEmpty), (drain.RowsRead, destination.SentRows.Count, drain.Stopped));
        Assert.Empty(DirtyKeys());
    }

    [Fact]
    public async Task ACancelledPass_LeavesItsRowsQueued_AsOrdinaryRows()
    {
        snapshot.Merge([("A1", "a", 1)], scope: "A");
        var destination = new ScriptedDestination
        {
            Plan = row => row.Forced ? ReplicationPlan.Send(null) : ReplicationPlan.Done(row.ReplicationStamp),
        };
        await Drain(Options(destination));
        Assert.Equal(1, snapshot.Store.ForceReplication(snapshot.Table, "a", DateTime.UtcNow.AddMinutes(1)));   // scopes ignore case

        Assert.Equal(1, snapshot.Store.CancelForcedReplication(snapshot.Table, "A"));
        var row = Assert.Single(snapshot.Store.ReadDirtyRows(snapshot.Table, null, 1000));
        Assert.False(row.Forced);

        await Drain(Options(destination));
        Assert.Empty(destination.SentRows);   // the queued row settled without a send
        Assert.Empty(DirtyKeys());
    }

    [Fact]
    public async Task AForcedPass_LeavesTombstonesAndParkedRowsAlone()
    {
        snapshot.Merge(Rows("K1", "K2", "K3"));
        var destination = new ScriptedDestination
        {
            Send = row => row.PrimaryKey == "K3"
                ? ReplicationSendResult.Failed("rejected", ReplicationFault.Row)
                : ReplicationSendResult.Sent(StampOf(row)),
        };
        for (var drain = 0; drain < SnapshotStore.MaxReplicationAttempts; drain++)
            await Drain(Options(destination));
        snapshot.Merge(Rows("K2", "K3"));   // K1 becomes a tombstone
        await Drain(Options(destination));

        var since = DateTime.UtcNow.AddMinutes(1);
        var marked = snapshot.Store.ForceReplication(snapshot.Table, sourceScope: null, since);

        Assert.Equal(1, marked);   // K2 only: K1 is deleted, K3 is parked
        Assert.Equal(["K2"], DirtyKeys());

        // A tombstone that is queued for its own reasons is never forced.
        snapshot.Merge(Rows("K3"));   // K2 disappears too
        var queued = snapshot.Store.ReadDirtyRows(snapshot.Table, null, 1000);
        Assert.False(Assert.Single(queued).Forced);
        Assert.True(queued[0].Deleted);

        // The same pass again is a no-op.
        Assert.Equal(0, snapshot.Store.ForceReplication(snapshot.Table, sourceScope: null, since));
    }

    [Fact]
    public async Task CosmosUpsertsAForcedRow_EvenWhenItsDocumentDidNotChange()
    {
        snapshot.Merge(Rows("K1", "K2"));
        var container = new CountingContainer();
        var replicator = new CosmosSnapshotReplicator(
            new SnapshotReplicationStateStore(snapshot.Store), new CountingTransport(container));
        var options = new CosmosSnapshotReplicatorOptions { Table = snapshot.Table, Families = [WidgetFamily] };
        await replicator.DrainAsync(options, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(2, container.Upserts);

        // Re-queued without forcing: the stamps match, so nothing is written.
        snapshot.Store.Execute("UPDATE data.\"Widget\" SET \"_LastReplicationDate\" = NULL");
        var replanned = await replicator.DrainAsync(options, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal((2, 0), (replanned.RowsRead, replanned.Upserted));

        snapshot.Store.ForceReplication(snapshot.Table, sourceScope: null, DateTime.UtcNow.AddMinutes(1));
        var forced = await replicator.DrainAsync(options, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal((2, 2), (forced.RowsRead, forced.Upserted));
        Assert.Equal(4, container.Upserts);
    }

    [Fact]
    public async Task TheDryRun_ListsWhatEveryRowWouldDo_InScope()
    {
        snapshot.Merge([("A1", "a", 1), ("A2", "b", 2), ("A3", "c", 3), ("A4", "d", 4), ("A5", "e", 5), ("A6", "f", 6)], scope: "A");
        snapshot.Merge([("B1", "g", 7)], scope: "B");
        var destination = new ScriptedDestination
        {
            Plan = row => row.PrimaryKey switch
            {
                "A1" => ReplicationPlan.Send(null, writes: [new ReplicationIntent("Record", "Post", "id-1", "dealer-a", "hash-1")]),
                "A2" => ReplicationPlan.Send(null),
                "A3" => ReplicationPlan.Hold("guard"),
                "A4" => ReplicationPlan.Fail("broken"),
                "A5" => ReplicationPlan.Done(null),
                _ => ReplicationPlan.Done(null, excluded: true),
            },
        };

        var result = await new SnapshotReplicator(snapshot.Store).RunOnceAsync(
            Options(destination, scopes: ["A"], dryRun: true, batchSize: 4),
            TestContext.Current.CancellationToken);

        Assert.Equal((6, 1, 1, 1, 1), (result.RowsRead, result.Upserted, result.Failed, result.Held, result.Excluded));
        var ops = new List<string>();
        using (var command = snapshot.Store.Connection.CreateCommand())
        {
            command.CommandText =
                "SELECT \"PrimaryKey\" || ' ' || \"Family\" || ' ' || \"Op\" || ' ' || coalesce(\"CosmosId\", '-') || ' ' || " +
                "coalesce(\"PartitionKey\", '-') || ' ' || coalesce(\"DocHash\", '-') FROM meta.ReconOps ORDER BY 1";
            using var reader = command.ExecuteReader();
            while (reader.Read())
                ops.Add(reader.GetString(0));
        }

        Assert.Equal(
        [
            "A1 Record Post id-1 dealer-a hash-1",
            "A2 Scripted Send - - -",
            "A3 Scripted Hold - - -",
            "A4 Scripted Fail - - -",
            "A6 (none) Excluded - - -",
        ], ops);

        // Nothing was recorded: every row is still queued.
        Assert.Equal(7, DirtyKeys().Count);
    }

    // ---- Registry ----------------------------------------------------------------------------

    private static SnapshotSource Source(
        string key,
        string? scope,
        bool replicationEnabled = true,
        IReplicationDestination? destination = null,
        IReadOnlyList<CosmosFamilyMapping>? families = null,
        TimeSpan? timeLimit = null,
        Func<SnapshotSourceContext, SnapshotMergeResult>? ingest = null) => new()
    {
        Key = key,
        SourceScope = scope,
        RecordIdentity = SourceRecordIdentityDescriptor.LogicalKey("Code"),
        Table = LoopTable,
        Cadence = TimeSpan.FromMinutes(1),
        Ingest = ingest ?? (_ => throw new InvalidOperationException("Not meant to run in this test.")),
        Destination = destination,
        Families = families,
        ReplicationEnabled = replicationEnabled,
        ReplicationTimeLimit = timeLimit,
    };

    [Fact]
    public void TheRegistry_SwitchesPerScope_OnlyWhenEverySourceHasAScope()
    {
        var destination = new ScriptedDestination();
        var registry = new SourceRegistry(
        [
            Source("a", "A", replicationEnabled: true, destination),
            Source("b", "B", replicationEnabled: false, destination),
        ]);

        var replication = registry.ReplicationFor(LoopTable.Name)!;
        Assert.True(replication.Enabled);
        Assert.Equal(["A"], replication.Scopes);
        Assert.True(registry.TableHasReplicationEnabled(LoopTable.Name));
        Assert.False(registry.TableHasReplicationEnabledCosmosFamily(LoopTable.Name));

        var unscoped = Assert.Throws<ArgumentException>(() => new SourceRegistry(
        [
            Source("a", "A", replicationEnabled: true, destination),
            Source("b", null, replicationEnabled: false, destination),
        ]));
        Assert.Contains("ReplicationEnabled", unscoped.Message);

        // Cosmos keeps the strict rule: a source switched off by mistake fails at start-up.
        IReadOnlyList<CosmosFamilyMapping> families = [new() { Family = "Widgets", Database = "db", Container = "c", Map = _ => null! }];
        Assert.Throws<ArgumentException>(() => new SourceRegistry(
        [
            Source("a", "A", replicationEnabled: true, destination: null, families: families),
            Source("b", "B", replicationEnabled: false, destination: null, families: families),
        ]));
    }

    [Fact]
    public void TheRegistry_RefusesMismatchedDestinationsAndLimits()
    {
        var one = new ScriptedDestination();
        var family = new CosmosFamilyMapping
        {
            Family = "Widget",
            Database = "D",
            Container = "C",
            Map = row => new CosmosDocument { Id = row.PrimaryKey, PartitionKey = [row.PrimaryKey], Body = new Dictionary<string, object?>() },
        };

        Assert.Contains("not both", Assert.Throws<ArgumentException>(() => new SourceRegistry(
            [Source("a", "A", destination: one, families: [family])])).Message);
        Assert.Contains("Destination", Assert.Throws<ArgumentException>(() => new SourceRegistry(
            [Source("a", "A", destination: one), Source("b", "B", destination: new ScriptedDestination())])).Message);
        Assert.Contains("ReplicationTimeLimit", Assert.Throws<ArgumentException>(() => new SourceRegistry(
            [Source("a", "A", destination: one, timeLimit: TimeSpan.FromSeconds(45)), Source("b", "B", destination: one)])).Message);
        Assert.Throws<ArgumentException>(() => new SourceRegistry(
            [Source("a", "A", destination: one, timeLimit: TimeSpan.Zero)]));
    }

    // ---- The agent loop ------------------------------------------------------------------------

    private static readonly SnapshotTableDefinition LoopTable = new("Widget",
        [new SnapshotColumn("Code", "VARCHAR"), new SnapshotColumn("Quantity", "INTEGER")]);

    private static Func<SnapshotSourceContext, SnapshotMergeResult> IngestOf(
        string key, string scope, Func<IEnumerable<(string Key, string Code, int Quantity)>> rows) => context =>
    {
        var staging = context.Store.CreateStagingTable(LoopTable);
        foreach (var row in rows())
        {
            context.Store.Execute(
                $"""
                INSERT INTO {staging.QualifiedName} ("Code", "Quantity", "_PrimaryKey", "_RowHash", "_SourceModified")
                SELECT "Code", "Quantity", ?, {RowHash.Expression(["Code", "Quantity"])}, NULL
                FROM (SELECT ? AS "Code", ? AS "Quantity")
                """,
                row.Key, row.Code, row.Quantity);
        }

        return SnapshotMerge.Execute(context.Store, LoopTable, staging, new SnapshotMergeOptions
        {
            Source = key,
            SourceScope = scope,
            DeletesEnabled = true,
        });
    };

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 11, 30, 18, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan by) => now += by;
    }

    [Fact]
    public async Task TheLoop_PumpsADestinationTable_PerScope_WithForcedPasses_AndNoCosmosClient()
    {
        var root = Path.Combine(Path.GetTempPath(), $"hawta-destination-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var clock = new ManualClock();
            var destination = new ScriptedDestination
            {
                Plan = row => row.Forced || row.ReplicationStamp != StampOf(row)
                    ? ReplicationPlan.Send(null)
                    : ReplicationPlan.Done(row.ReplicationStamp),
            };
            var registry = new SourceRegistry(
            [
                Source("widgets/A", "A", replicationEnabled: true, destination,
                    ingest: IngestOf("widgets/A", "A", () => [("A1", "a", 1), ("A2", "b", 2)])),
                Source("widgets/B", "B", replicationEnabled: false, destination,
                    ingest: IngestOf("widgets/B", "B", () => [("B1", "c", 3)])),
            ]);
            var events = new List<SnapshotAgentEvent>();
            using var loop = new SnapshotAgentLoop(new SnapshotAgentOptions
            {
                Registry = registry,
                WriteDatabasePath = Path.Combine(root, "write.duckdb"),
                PublishDirectory = Path.Combine(root, "publish"),
                SnapshotName = "destination-test",
                TimeProvider = clock,
                OnEvent = events.Add,
            }, cosmosClient: null);

            var first = await loop.RunCycleAsync(TestContext.Current.CancellationToken);

            // Scope B is switched off: its row is never read, and stays queued.
            var pumpRun = Assert.Single(first.Pumps);
            Assert.Equal((2, 2, "QueueEmpty"), (pumpRun.RowsRead, pumpRun.Upserted, pumpRun.StopReason));
            Assert.Equal(["A1", "A2"], destination.SentRows.Select(row => row.PrimaryKey).Order());
            Assert.Equal(["B1"], loop.Store!.ReadDirtyRows(LoopTable, null, 100).Select(row => row.PrimaryKey));

            // The manifest counts what the table still owes, for any destination.
            var widget = PublishedSnapshot.ReadNewest(Path.Combine(root, "publish"), "destination-test")!
                .Tables.Single(table => table.Table == LoopTable.Name);
            Assert.Equal(1L, widget.ReplicationPending);

            // A forced pass from the destination: scope A again, unchanged rows included; never B.
            // The rows were recorded by the store's own clock, so the window is set on that clock.
            destination.Passes = [new ReplicationForcedPass(null, DateTime.UtcNow.AddMinutes(1))];
            clock.Advance(TimeSpan.FromMinutes(1));
            var second = await loop.RunCycleAsync(TestContext.Current.CancellationToken);

            Assert.Equal(2, second.Pumps.Single().Upserted);
            Assert.Equal(4, destination.SentRows.Count);
            Assert.DoesNotContain(destination.SentRows, row => row.PrimaryKey == "B1");
            Assert.Contains(events, e => e.Message.Contains("forced pass for scope A queued 2 row(s)"));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* Windows file-lock stragglers */ }
        }
    }

    [Fact]
    public async Task TheLoop_ContainsADestinationThatThrows_ToItsOwnTable()
    {
        var root = Path.Combine(Path.GetTempPath(), $"hawta-destination-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var destination = new ScriptedDestination
            {
                Plan = _ => throw new InvalidOperationException("a bug in the destination"),
            };
            var registry = new SourceRegistry(
            [
                Source("widgets/A", "A", replicationEnabled: true, destination,
                    ingest: IngestOf("widgets/A", "A", () => [("A1", "a", 1), ("A2", "b", 2)])),
            ]);
            var events = new List<SnapshotAgentEvent>();
            using var loop = new SnapshotAgentLoop(new SnapshotAgentOptions
            {
                Registry = registry,
                WriteDatabasePath = Path.Combine(root, "write.duckdb"),
                PublishDirectory = Path.Combine(root, "publish"),
                SnapshotName = "destination-test",
                TimeProvider = new ManualClock(),
                OnEvent = events.Add,
            }, cosmosClient: null);

            var cycle = await loop.RunCycleAsync(TestContext.Current.CancellationToken);

            // Every row fails alone too, so the destination itself is failing: no row is charged.
            Assert.Equal("DestinationFailed", Assert.Single(cycle.Pumps).StopReason);
            Assert.Equal(SnapshotPublishStatus.Published, cycle.Publish!.Status);
            Assert.Contains(events, e => e.Level == SnapshotAgentEventLevel.Error && e.Message.Contains("destination Scripted failed"));
            var queued = loop.Store!.ReadDirtyRows(LoopTable, null, 100);
            Assert.Equal(["A1", "A2"], queued.Select(row => row.PrimaryKey));
            Assert.All(queued, row => Assert.Equal(0, Convert.ToInt32(loop.Store.ExecuteScalar(
                "SELECT \"_ReplicationAttempts\" FROM data.\"Widget\" WHERE \"_PrimaryKey\" = ?", row.PrimaryKey))));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* Windows file-lock stragglers */ }
        }
    }

    // ---- Cosmos fakes ----------------------------------------------------------------------------

    private static readonly CosmosFamilyMapping WidgetFamily = new()
    {
        Family = "Widget",
        Database = "D",
        Container = "C",
        Map = row => new CosmosDocument
        {
            Id = row.PrimaryKey,
            PartitionKey = [row.PrimaryKey],
            Body = new Dictionary<string, object?> { ["Code"] = row.Values["Code"] },
        },
    };

    private sealed class CountingContainer : ICosmosSnapshotContainer
    {
        private int upserts;
        public int Upserts => Volatile.Read(ref upserts);

        public Task<CosmosTransportResponse> UpsertAsync(CosmosDocument document, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref upserts);
            return Task.FromResult(new CosmosTransportResponse(HttpStatusCode.OK, true, 1, null, null));
        }

        public Task<CosmosTransportResponse> DeleteAsync(
            string id, IReadOnlyList<object?> partitionKey, CancellationToken cancellationToken) =>
            Task.FromResult(new CosmosTransportResponse(HttpStatusCode.NoContent, true, 1, null, null));
    }

    private sealed class CountingTransport(ICosmosSnapshotContainer container) : ICosmosSnapshotTransport
    {
        public ICosmosSnapshotContainer GetContainer(string database, string containerName) => container;
    }
}
