using Azure.Storage.Blobs;
using System.Net.Sockets;
using Xunit;

namespace ShiftSoftware.ADP.Hawta.Tests;

/// <summary>
/// The loop with a real write gate, against Azurite: what a cycle records about the gate and its
/// hand-off, taking back a gate that the same loop left active, and going on after a silent end. Skipped
/// when Azurite is not listening on 127.0.0.1:10000.
/// </summary>
public sealed class SnapshotAgentLoopWriteGateTests : IDisposable
{
    private const string DevelopmentStorage = "UseDevelopmentStorage=true";

    private readonly string root = Path.Combine(Path.GetTempPath(), $"hawta-loop-gate-{Guid.NewGuid():N}");

    public SnapshotAgentLoopWriteGateTests() => Directory.CreateDirectory(root);

    public void Dispose()
    {
        try { Directory.Delete(root, recursive: true); } catch { /* Windows file-lock stragglers */ }
    }

    private static readonly SnapshotTableDefinition Table = new("Widget",
        [new SnapshotColumn("Code", "VARCHAR"), new SnapshotColumn("Quantity", "INTEGER")]);

    private static bool AzuriteIsRunning()
    {
        try
        {
            using var client = new TcpClient();
            return client.ConnectAsync("127.0.0.1", 10000).Wait(TimeSpan.FromSeconds(1));
        }
        catch
        {
            return false;
        }
    }

    private static async Task<SnapshotWriteGateOptions> GateAsync(TimeSpan? handoffLimit = null, TimeSpan? takeOverAfter = null)
    {
        var options = new SnapshotWriteGateOptions
        {
            ConnectionString = DevelopmentStorage,
            GateName = $"gate-{Guid.NewGuid():N}",
            LeaseDuration = TimeSpan.FromSeconds(15),
            RenewInterval = TimeSpan.FromSeconds(5),
            HandoffOperationTimeout = handoffLimit ?? TimeSpan.FromSeconds(7),
            TakeOverAfter = takeOverAfter,
            MinimumTakeOverAfter = TimeSpan.FromSeconds(1),
        };
        await new BlobContainerClient(DevelopmentStorage, options.ContainerName)
            .CreateIfNotExistsAsync(cancellationToken: TestContext.Current.CancellationToken);
        return options;
    }

    /// <summary>What a holder of another process leaves when it ends in the middle of its work, once its lease ran out.</summary>
    private static Task EndAnotherHolderSilentlyAsync(SnapshotWriteGateOptions gate) =>
        new BlobContainerClient(DevelopmentStorage, gate.ContainerName)
            .GetBlobClient(gate.GateName)
            .UploadAsync(WriteGateMarkerCodec.Active("another-holder", DateTimeOffset.UtcNow), overwrite: true,
                TestContext.Current.CancellationToken);

    private SnapshotAgentLoop Loop(
        SnapshotWriteGateOptions gate, Action? duringIngest = null, List<SnapshotAgentEvent>? events = null,
        TimeSpan? publishCadence = null) =>
        new(new SnapshotAgentOptions
        {
            Registry = new SourceRegistry(
            [
                new SnapshotSource
                {
                    Key = "widgets",
                    RecordIdentity = SourceRecordIdentityDescriptor.LogicalKey("Code"),
                    Table = Table,
                    Cadence = TimeSpan.FromMinutes(5),
                    Ingest = context =>
                    {
                        duringIngest?.Invoke();
                        var staging = context.Store.CreateStagingTable(Table);
                        context.Store.Execute(
                            $"""
                            INSERT INTO {staging.QualifiedName} ("Code", "Quantity", "_PrimaryKey", "_RowHash", "_SourceModified")
                            SELECT 'alpha', 1, 'W1', {RowHash.Expression(["Code", "Quantity"])}, NULL
                            FROM (SELECT 'alpha' AS "Code", 1 AS "Quantity")
                            """);
                        return SnapshotMerge.Execute(context.Store, Table, staging, new SnapshotMergeOptions
                        {
                            Source = "widgets",
                            DeletesEnabled = true,
                        });
                    },
                },
            ]),
            WriteDatabasePath = Path.Combine(root, "write.duckdb"),
            PublishDirectory = Path.Combine(root, "publish"),
            SnapshotName = "agent-gate-test",
            PublishCadence = publishCadence ?? TimeSpan.FromMinutes(1),
            WriteGate = gate,
            OnEvent = entry => events?.Add(entry),
            RunLog = new SnapshotRunLogOptions { Store = new LocalPublishStore(Path.Combine(root, "run-log")) },
        }, cosmosClient: null);

    private static object? Cell(SnapshotAgentLoop loop, string column, string cycleId) =>
        loop.Store.ExecuteScalar($"SELECT \"{column}\" FROM meta.CycleRuns WHERE \"CycleId\" = ?", cycleId);

    [Fact]
    public async Task ARanCycle_RecordsItsCleanHandoff_AndThePause()
    {
        Assert.SkipWhen(!AzuriteIsRunning(), "Azurite is not running on 127.0.0.1:10000.");
        using var loop = Loop(await GateAsync());

        var cycle = await loop.RunCycleAsync(TestContext.Current.CancellationToken);

        Assert.True(cycle.GateAcquired);
        Assert.Equal("Ran", Cell(loop, "Outcome", cycle.CycleId!));
        Assert.Equal("Clean", Cell(loop, "HandoffOutcome", cycle.CycleId!));
        Assert.True(Convert.ToDouble(Cell(loop, "HandoffMs", cycle.CycleId!)) > 0);
        Assert.Equal(false, Cell(loop, "GateRecovered", cycle.CycleId!));
        Assert.True(Convert.ToDouble(Cell(loop, "GcPauseMs", cycle.CycleId!)) >= 0);
        Assert.True(Convert.ToDouble(Cell(loop, "WorkingSetMb", cycle.CycleId!)) > 0);
    }

    [Fact]
    public async Task AMarkerLeftByAnotherHolder_IsRecordedAsRecoveryRequired()
    {
        Assert.SkipWhen(!AzuriteIsRunning(), "Azurite is not running on 127.0.0.1:10000.");
        var gate = await GateAsync();
        using var loop = Loop(gate);
        await loop.RunCycleAsync(TestContext.Current.CancellationToken); // opens the store

        await EndAnotherHolderSilentlyAsync(gate);

        var refusal = await Assert.ThrowsAsync<SnapshotWriteGateRecoveryRequiredException>(
            () => loop.RunSourceOnceAsync("widgets", TestContext.Current.CancellationToken));

        Assert.Equal(SnapshotWriteGateFailureKind.UncleanTakeover, refusal.Kind);
        var row = loop.Store.ExecuteScalar(
            "SELECT \"Error\" FROM meta.CycleRuns WHERE \"Outcome\" = 'RecoveryRequired'") as string;
        Assert.NotNull(row);
        Assert.Contains("another-holder", row, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFailedHandoff_IsTakenBackByTheSameLoop_OnceTheOldLeaseEnds()
    {
        Assert.SkipWhen(!AzuriteIsRunning(), "Azurite is not running on 127.0.0.1:10000.");
        // A limit of 1 ms makes every hand-off fail, the way a pause of the whole process does.
        using var loop = Loop(await GateAsync(handoffLimit: TimeSpan.FromMilliseconds(1)));

        var failure = await Assert.ThrowsAsync<SnapshotWriteGateRecoveryRequiredException>(
            () => loop.RunCycleAsync(TestContext.Current.CancellationToken));
        Assert.Equal(SnapshotWriteGateFailureKind.HandoffFailed, failure.Kind);
        Assert.NotEqual("Clean", loop.Store.ExecuteScalar("SELECT \"HandoffOutcome\" FROM meta.CycleRuns"));

        // The old lease is not released after a failed hand-off, so the next cycles find it held
        // until it runs out (15 s here), then the loop takes the gate back.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(45);
        var takenBack = false;
        while (!takenBack && DateTime.UtcNow < deadline)
        {
            try
            {
                var cycle = await loop.RunSourceOnceAsync("widgets", TestContext.Current.CancellationToken);
                Assert.False(cycle.GateAcquired, "With a 1 ms limit a cycle that passes the gate cannot hand off cleanly.");
            }
            catch (SnapshotWriteGateRecoveryRequiredException exception)
            {
                Assert.Equal(SnapshotWriteGateFailureKind.HandoffFailed, exception.Kind);
                takenBack = true;
            }

            if (!takenBack)
                await Task.Delay(1000, TestContext.Current.CancellationToken);
        }

        Assert.True(takenBack, "The loop did not take its own gate back within 45 seconds.");
        Assert.Equal(1L, Convert.ToInt64(loop.Store.ExecuteScalar(
            "SELECT count(*) FROM meta.CycleRuns WHERE \"GateRecovered\" AND \"Outcome\" = 'Ran'")));
        Assert.Equal(0L, Convert.ToInt64(loop.Store.ExecuteScalar(
            "SELECT count(*) FROM meta.CycleRuns WHERE \"Outcome\" = 'RecoveryRequired'")));
    }

    [Fact]
    public async Task AFailedCycle_ThatAlsoFailsItsHandoff_IsNeverTakenBack()
    {
        Assert.SkipWhen(!AzuriteIsRunning(), "Azurite is not running on 127.0.0.1:10000.");
        // A limit of 1 ms makes every hand-off fail. The ingest turns the publish folder into a file while the gate
        // is held, so the publish throws, the cycle ends as Failed, and its holder never confirms that its work stopped.
        var publish = Path.Combine(root, "publish");
        var sabotage = true;
        using var loop = Loop(await GateAsync(handoffLimit: TimeSpan.FromMilliseconds(1)), () =>
        {
            if (!sabotage)
                return;
            sabotage = false;
            if (Directory.Exists(publish))
                Directory.Delete(publish, recursive: true);
            File.WriteAllText(publish, "not a directory");
        });

        await Assert.ThrowsAnyAsync<Exception>(() => loop.RunCycleAsync(TestContext.Current.CancellationToken));
        Assert.Equal(1L, Convert.ToInt64(loop.Store.ExecuteScalar(
            "SELECT count(*) FROM meta.CycleRuns WHERE \"Outcome\" = 'Failed'")));
        File.Delete(publish);
        Directory.CreateDirectory(publish);

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(45);
        SnapshotWriteGateRecoveryRequiredException? refusal = null;
        while (refusal is null && DateTime.UtcNow < deadline)
        {
            try
            {
                var cycle = await loop.RunSourceOnceAsync("widgets", TestContext.Current.CancellationToken);
                Assert.False(cycle.GateAcquired, "A gate left active by an unconfirmed cycle must not be taken back.");
                await Task.Delay(1000, TestContext.Current.CancellationToken);
            }
            catch (SnapshotWriteGateRecoveryRequiredException exception)
            {
                refusal = exception;
            }
        }

        Assert.NotNull(refusal);
        Assert.Equal(SnapshotWriteGateFailureKind.UncleanTakeover, refusal.Kind);
        Assert.Equal(1L, Convert.ToInt64(loop.Store.ExecuteScalar(
            "SELECT count(*) FROM meta.CycleRuns WHERE \"Outcome\" = 'RecoveryRequired'")));
        Assert.Equal(0L, Convert.ToInt64(loop.Store.ExecuteScalar(
            "SELECT count(*) FROM meta.CycleRuns WHERE \"GateRecovered\"")));
    }

    [Fact]
    public async Task AfterASilentEndOfAnotherProcess_TheLoopWaits_ThenBeginsAgainFromThePublishedSet()
    {
        Assert.SkipWhen(!AzuriteIsRunning(), "Azurite is not running on 127.0.0.1:10000.");
        var gate = await GateAsync(takeOverAfter: TimeSpan.FromSeconds(3));
        var events = new List<SnapshotAgentEvent>();
        using var loop = Loop(gate, events: events, publishCadence: TimeSpan.Zero);
        await loop.RunCycleAsync(TestContext.Current.CancellationToken);
        loop.Store!.Execute("CREATE TABLE data.OldDatabase (\"Id\" INTEGER)");
        var firstBoot = loop.BootId;
        await EndAnotherHolderSilentlyAsync(gate);

        for (var look = 0; look < 3; look++)
        {
            var waiting = await loop.RunCycleAsync(TestContext.Current.CancellationToken);
            Assert.False(waiting.GateAcquired);
        }

        Assert.Equal(3L, Convert.ToInt64(loop.Store.ExecuteScalar(
            "SELECT count(*) FROM meta.CycleRuns WHERE \"Outcome\" = 'WaitingToTakeOver'")));
        Assert.Single(events, entry => entry.Message.Contains("takes over in", StringComparison.Ordinal));
        Assert.Equal(firstBoot, loop.BootId);

        await Task.Delay(TimeSpan.FromSeconds(3.5), TestContext.Current.CancellationToken);
        var cycle = await loop.RunCycleAsync(TestContext.Current.CancellationToken);

        Assert.True(cycle.ColdStartRebuild);
        Assert.Single(cycle.Sources); // read again, long before its interval is over
        Assert.Equal(true, Cell(loop, "GateTookOver", cycle.CycleId!));
        Assert.Equal(0L, Convert.ToInt64(loop.Store.ExecuteScalar(
            "SELECT count(*) FROM information_schema.tables WHERE table_name = 'OldDatabase'")));
        Assert.Equal(1L, Convert.ToInt64(loop.Store.ExecuteScalar("SELECT count(*) FROM data.\"Widget\"")));

        // The history of the old database is in the run log, under the old boot id.
        Assert.NotEqual(firstBoot, loop.BootId);
        Assert.StartsWith(loop.BootId, cycle.CycleId, StringComparison.Ordinal);
        var runLog = Path.Combine(root, "run-log").Replace('\\', '/');
        Assert.Equal(3L, Convert.ToInt64(loop.Store.ExecuteScalar(
            $"SELECT count(*) FROM read_parquet('{runLog}/cycle-runs/*/{firstBoot}.parquet') WHERE \"Outcome\" = 'WaitingToTakeOver'")));
        Assert.Equal(1L, Convert.ToInt64(loop.Store.ExecuteScalar(
            $"SELECT count(*) FROM read_parquet('{runLog}/cycle-runs/*/{loop.BootId}.parquet') WHERE \"CycleId\" = '{cycle.CycleId}'")));

        var next = await loop.RunCycleAsync(TestContext.Current.CancellationToken);
        Assert.False(next.ColdStartRebuild);
        Assert.Equal(false, Cell(loop, "GateTookOver", next.CycleId!));
    }

    [Fact]
    public async Task AfterItsOwnSilentEnd_TheLoopTakesOver_AndKeepsItsDatabase()
    {
        Assert.SkipWhen(!AzuriteIsRunning(), "Azurite is not running on 127.0.0.1:10000.");
        // The first cycle fails, and with a limit of 1 ms its hand-off fails too: nobody can say that its work stopped.
        var publish = Path.Combine(root, "publish");
        var fail = true;
        using var loop = Loop(
            await GateAsync(handoffLimit: TimeSpan.FromMilliseconds(1), takeOverAfter: TimeSpan.FromSeconds(2)),
            duringIngest: () =>
            {
                if (!fail)
                    return;
                fail = false;
                if (Directory.Exists(publish))
                    Directory.Delete(publish, recursive: true);
                File.WriteAllText(publish, "not a directory");
            });
        await Assert.ThrowsAnyAsync<Exception>(() => loop.RunCycleAsync(TestContext.Current.CancellationToken));
        var boot = loop.BootId;
        File.Delete(publish);

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(45);
        var tookOver = false;
        while (!tookOver && DateTime.UtcNow < deadline)
        {
            try
            {
                await loop.RunSourceOnceAsync("widgets", TestContext.Current.CancellationToken);
                await Task.Delay(1000, TestContext.Current.CancellationToken);
            }
            catch (SnapshotWriteGateRecoveryRequiredException exception)
            {
                Assert.Equal(SnapshotWriteGateFailureKind.HandoffFailed, exception.Kind); // it worked, and 1 ms is too short again
                tookOver = true;
            }
        }

        Assert.Equal(1L, Convert.ToInt64(loop.Store!.ExecuteScalar(
            "SELECT count(*) FROM meta.CycleRuns WHERE \"GateTookOver\" AND \"Outcome\" = 'Ran' AND NOT \"ColdStart\"")));
        Assert.Equal(1L, Convert.ToInt64(loop.Store.ExecuteScalar(
            "SELECT count(*) FROM meta.CycleRuns WHERE \"Outcome\" = 'Failed'"))); // the same database as before
        Assert.Equal(boot, loop.BootId);
    }
}
