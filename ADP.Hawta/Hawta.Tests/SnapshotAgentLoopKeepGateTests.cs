using System.Collections.Concurrent;
using System.Diagnostics;
using Xunit;

namespace ShiftSoftware.ADP.Hawta.Tests;

/// <summary>
/// The endless loop with <see cref="SnapshotAgentOptions.KeepGate"/> and with reads between cycles
/// (<see cref="SnapshotSource.ReadBetweenCycles"/>). The loop runs on its own while the test moves the clock of the
/// schedule; the waits themselves are short and real. The gate blob is in memory, with Azure's lease rules.
/// </summary>
public sealed class SnapshotAgentLoopKeepGateTests : IDisposable
{
    private static readonly TimeSpan Fifteen = TimeSpan.FromMinutes(15);

    private readonly string root = Path.Combine(Path.GetTempPath(), $"hawta-keep-gate-{Guid.NewGuid():N}");
    private readonly ScheduleClock clock = new();
    private readonly GateBlob blob = new(TimeProvider.System);
    private readonly ConcurrentQueue<SnapshotAgentEvent> events = new();

    public SnapshotAgentLoopKeepGateTests() => Directory.CreateDirectory(root);

    public void Dispose()
    {
        try { Directory.Delete(root, recursive: true); } catch { /* Windows file-lock stragglers */ }
    }

    // ---- The kept gate ---------------------------------------------------------------------------------

    [Fact]
    public async Task OneLeaseServesEveryCycle_TheMarkerIsCleanBetweenThem_AndAStopHandsTheGateBack()
    {
        var app = new Reader("app", group: null);
        using var loop = Loop([app.Source(TimeSpan.FromMinutes(1), between: false)], Gate("a"));
        var (run, stop) = Start(loop);
        await WaitUntilAsync(() => app.Merges == 1 && IsClean(), "the first cycle");
        var holder = blob.Marker.HolderId;

        for (var minute = 2; minute <= 4; minute++)
        {
            await AdvanceAsync(loop, TimeSpan.FromMinutes(1));
            await WaitUntilAsync(() => app.Merges == minute && IsClean(), $"the cycle of minute {minute}");
        }

        Assert.Equal(1, blob.Leases);
        Assert.Equal(holder, blob.Marker.HolderId);
        Assert.True(blob.IsLeased);

        await StopAsync(run, stop);
        Assert.False(blob.IsLeased);
        Assert.True(IsClean());
    }

    [Fact]
    public async Task ACleanWriteThatFailsOnce_IsTriedAgainAtOnce()
    {
        var app = new Reader("app", group: null) { DuringTheMerge = () => blob.FailTheNextWrite = true };
        using var loop = Loop([app.Source(TimeSpan.FromMinutes(1), between: false)], Gate("a"));
        var (run, stop) = Start(loop);

        await WaitUntilAsync(() => app.Merges == 1 && IsClean(), "the first cycle, with the marker clean");
        await TwoMorePassesAsync(loop);

        await StopAsync(run, stop);
        Assert.False(blob.FailTheNextWrite); // the clean write after the merge failed
        Assert.DoesNotContain(events, entry => entry.Message.Contains("could not be written clean", StringComparison.Ordinal));
        Assert.Equal(1, blob.Leases);
    }

    [Fact]
    public void AReadThatFailedByItself_KeepsItsOutcomeWhenItIsGivenUp()
    {
        var failing = new SnapshotSource
        {
            Key = "failing",
            RecordIdentity = SourceRecordIdentityDescriptor.LogicalKey("Code"),
            Table = new SnapshotTableDefinition("T_failing", [new SnapshotColumn("Code", "VARCHAR")]),
            Cadence = Fifteen,
            ReadBetweenCycles = true,
            Fetch = _ => throw new InvalidOperationException("The dealer's box did not answer."),
        };
        var reads = new SnapshotReadsBetweenCycles(new SnapshotAgentOptions
        {
            Registry = new SourceRegistry([failing]),
            WriteDatabasePath = Path.Combine(root, "write.duckdb"),
            PublishDirectory = Path.Combine(root, "publish"),
            SnapshotName = "keep-gate-test",
            TimeProvider = clock,
        });

        reads.Start([failing]);
        Assert.True(SpinWait.SpinUntil(() => reads.HasEnded(failing), TimeSpan.FromSeconds(10)));
        var (source, fetched) = Assert.Single(reads.GiveUpAll(SnapshotFetchOutcome.ThrownAway));

        Assert.Same(failing, source);
        Assert.Equal(SnapshotFetchOutcome.Failed, fetched.Outcome);
        Assert.Equal("The dealer's box did not answer.", fetched.Failure!.Message);
    }

    [Fact]
    public async Task AfterItsOwnLoss_TheLoopKeepsItsDatabase_AfterAnotherHoldersWork_ItBeginsAgain()
    {
        var app = new Reader("app", group: null);
        var allowed = true;
        using var loop = Loop([app.Source(TimeSpan.FromMinutes(1), between: false)], Gate("a", () => Volatile.Read(ref allowed)));
        var (run, stop) = Start(loop);
        await WaitUntilAsync(() => app.Merges == 1 && IsClean(), "the first cycle");
        var boot = loop.BootId;

        // Nobody else worked while the lease was lost: the database is still right.
        blob.StopRenewing();
        await WaitUntilAsync(() => blob.Leases == 2 && blob.IsLeased, "the gate taken again");
        await AdvanceAsync(loop, TimeSpan.FromMinutes(1));
        await WaitUntilAsync(() => app.Merges == 2 && IsClean(), "a cycle after the loss");
        Assert.Equal(boot, loop.BootId);
        Assert.Single(events, entry => entry.Message.StartsWith("The write gate was lost", StringComparison.Ordinal));

        // Another process works while this one waits: its rows are newer, so this one begins again.
        Volatile.Write(ref allowed, false);
        blob.StopRenewing();
        await WaitUntilAsync(() => !blob.IsLeased, "the second loss");
        var other = await SnapshotWriteGate.TryAcquireAsync(Gate("b"), TestContext.Current.CancellationToken);
        Assert.NotNull(other);
        await other.DisposeAsync();
        Volatile.Write(ref allowed, true);

        await WaitUntilAsync(() => loop.BootId != boot && app.Merges == 3, "beginning again, with every source due at once");
        await StopAsync(run, stop);
        Assert.Contains(events, entry => entry.Message.StartsWith("Cold start: rebuilt", StringComparison.Ordinal));
        Assert.Single(events, entry => entry.Message.Contains("beginning again from the published set", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WithTheGateKept_TheLoopCleansUpThePublishedSet_ByAge()
    {
        var app = new Reader("app", group: null);
        using var loop = Loop([app.Source(TimeSpan.FromHours(1), between: false)], Gate("a"));
        var (run, stop) = Start(loop);
        await WaitUntilAsync(() => app.Merges == 1 && IsClean(), "the first cycle");

        // Files of a publish that never got its manifest. Nothing is merged now, so nothing is published, and only
        // the cleanup can remove them: the old one, and not the one that a publish may still be writing.
        var folder = Path.Combine(root, "publish", "T_app");
        var old = Path.Combine(folder, "20260701000000000.parquet");
        var young = Path.Combine(folder, "20260801121500000.parquet");
        File.WriteAllText(old, "x");
        File.WriteAllText(young, "x");
        File.SetLastWriteTimeUtc(old, new DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(young, clock.GetUtcNow().UtcDateTime.AddMinutes(20));

        await AdvanceAsync(loop, TimeSpan.FromMinutes(31));
        await WaitUntilAsync(() => events.Any(entry => entry.Message.StartsWith("Cleanup: deleted", StringComparison.Ordinal)),
            "the cleanup");
        await StopAsync(run, stop);

        Assert.False(File.Exists(old));
        Assert.True(File.Exists(young));
        Assert.Equal(1, app.Merges);
    }

    // ---- Reads between cycles ---------------------------------------------------------------------------

    [Fact]
    public async Task TheFirstCycle_WaitsForItsReads_SoItsPublishIsComplete()
    {
        var slow = new Reader("slow", "dealer-1") { Holds = number => number == 1 };
        var quick = new Reader("quick", "dealer-2");
        using var loop = Loop([slow.Source(Fifteen, between: true), quick.Source(Fifteen, between: true)], Gate("a"));
        var (run, stop) = Start(loop);

        await WaitUntilAsync(() => quick.Reads == 1 && slow.Running == 1, "both first reads");
        await Task.Delay(300, TestContext.Current.CancellationToken);
        Assert.Equal(0, quick.Merges);
        Assert.DoesNotContain(events, entry => entry.Message.StartsWith("Published", StringComparison.Ordinal));

        slow.Let();
        await WaitUntilAsync(() => events.Any(entry => entry.Message.StartsWith("Published", StringComparison.Ordinal)),
            "the first publish");
        Assert.Equal(1, slow.Merges);
        Assert.Equal(1, quick.Merges);
        await StopAsync(run, stop);
    }

    [Fact]
    public async Task ASlowRead_HoldsUpNoOtherWork_AndALaterCycleMergesIt()
    {
        var slow = new Reader("slow", "dealer-1") { Holds = number => number == 2 };
        var quick = new Reader("quick", "dealer-2");
        var app = new Reader("app", group: null);
        using var loop = Loop(
            [slow.Source(Fifteen, between: true), quick.Source(Fifteen, between: true), app.Source(TimeSpan.FromMinutes(1), between: false)],
            gate: null);
        var (run, stop) = Start(loop);
        await WaitUntilAsync(() => slow.Merges == 1 && quick.Merges == 1 && app.Merges == 1, "the first cycle");

        await AdvanceAsync(loop, Fifteen);
        await WaitUntilAsync(() => quick.Merges == 2 && app.Merges == 2 && slow.Running == 1,
            "the quick read, while the slow one goes on");
        for (var minute = 3; minute <= 5; minute++)
        {
            await AdvanceAsync(loop, TimeSpan.FromMinutes(1));
            await WaitUntilAsync(() => app.Merges == minute, "a cycle while the slow read goes on");
        }

        Assert.Equal(1, slow.Merges);
        slow.Let();
        await WaitUntilAsync(() => slow.Merges == 2, "the merge of the slow read");
        await StopAsync(run, stop);

        Assert.Equal(2, slow.Reads);
        Assert.Equal("Merged", Outcomes(loop));
    }

    [Fact]
    public async Task AReadOverItsTimeLimit_IsCancelled_RecordedAsFailed_AndKeepsItsPlaceUntilItEnds()
    {
        var slow = new Reader("slow", "dealer-1") { Holds = number => number == 2, IgnoresCancel = true };
        using var loop = Loop([slow.Source(Fifteen, between: true)], gate: null);
        var (run, stop) = Start(loop);
        await WaitUntilAsync(() => slow.Merges == 1, "the first cycle");

        await AdvanceAsync(loop, Fifteen);
        await WaitUntilAsync(() => slow.Running == 1, "the second read");
        await AdvanceAsync(loop, TimeSpan.FromMinutes(31));
        await WaitUntilAsync(() => events.Any(entry => entry is { Level: SnapshotAgentEventLevel.Error, SourceKey: "slow", Exception: TimeoutException }),
            "the read recorded as failed");
        await WaitUntilAsync(() => slow.LastToken.IsCancellationRequested, "the cancel of the read");

        // Due again, but the cancelled read has not ended: no second read goes to the same box. Said once.
        await AdvanceAsync(loop, TimeSpan.FromMinutes(20));
        await WaitUntilAsync(() => events.Any(entry => entry.Message.Contains("has not ended", StringComparison.Ordinal)), "the warning");
        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.Equal(2, slow.Reads);

        slow.Let();
        await WaitUntilAsync(() => slow.Merges == 2, "a new read once the old one ended");
        await StopAsync(run, stop);

        Assert.Equal(3, slow.Reads);
        Assert.Single(events, entry => entry.Message.Contains("has not ended", StringComparison.Ordinal));
        Assert.Equal("Cancelled,Merged", Outcomes(loop));
        Assert.Equal(1L, Count(loop, $"SELECT count(*) FROM meta.SyncRuns WHERE \"Source\" = 'slow' AND \"Status\" = '{SnapshotMerge.FetchFailedStatus}'"));
    }

    [Fact]
    public async Task AGateLostDuringARead_ThrowsTheReadAway_AndTheSourceIsReadAgainAtOnce()
    {
        var slow = new Reader("slow", "dealer-1") { Holds = number => number == 2 };
        using var loop = Loop([slow.Source(Fifteen, between: true)], Gate("a"));
        var (run, stop) = Start(loop);
        await WaitUntilAsync(() => slow.Merges == 1 && IsClean(), "the first cycle");

        await AdvanceAsync(loop, Fifteen);
        await WaitUntilAsync(() => slow.Running == 1, "the second read");
        await TwoMorePassesAsync(loop); // the publish of that pass has ended: the lease is lost between two cycles
        blob.StopRenewing();
        await WaitUntilAsync(() => slow.Reads == 3 && slow.Merges == 2, "the read again, under the gate taken again");
        await StopAsync(run, stop);

        Assert.Contains(events, entry => entry.Message.StartsWith("The write gate was lost", StringComparison.Ordinal)
                                         && entry.Message.Contains("1 read(s)", StringComparison.Ordinal));
        Assert.Equal("Merged,ThrownAway", Outcomes(loop));
    }

    [Fact]
    public async Task AStop_HandsTheGateBackFirst_ThenCancelsTheReads_AndWaitsOnlyALittle()
    {
        var slow = new Reader("slow", "dealer-1") { Holds = number => number == 2, IgnoresCancel = true };
        using var loop = Loop([slow.Source(Fifteen, between: true)], Gate("a"));
        var (run, stop) = Start(loop);
        await WaitUntilAsync(() => slow.Merges == 1 && IsClean(), "the first cycle");
        await AdvanceAsync(loop, Fifteen);
        await WaitUntilAsync(() => slow.Running == 1, "the second read");
        var leasedAtTheCancel = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        slow.LastToken.Register(() => leasedAtTheCancel.TrySetResult(blob.IsLeased));

        var stopping = Stopwatch.StartNew();
        await StopAsync(run, stop);
        stopping.Stop();

        Assert.False(await leasedAtTheCancel.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.True(stopping.Elapsed < TimeSpan.FromSeconds(3), $"The stop took {stopping.Elapsed}.");
        Assert.False(blob.IsLeased);
        Assert.True(IsClean());
        Assert.Equal("Cancelled,Merged", Outcomes(loop));
        slow.Let();
    }

    [Fact]
    public async Task OverManyRounds_TheLimitsHold_NoSourceIsLeftBehind_AndTheLoopDoesNotSpin()
    {
        var concurrency = new Concurrency();
        var readers = Enumerable.Range(0, 6)
            .Select(index => new Reader($"view{index}", $"dealer-{index % 2}") { ReadTime = TimeSpan.FromMilliseconds(40) })
            .ToList();
        using var loop = Loop([.. readers.Select(reader => reader.Source(Fifteen, between: true, concurrency))], gate: null, degree: 3);
        var (run, stop) = Start(loop);
        await WaitUntilAsync(() => readers.All(reader => reader.Merges == 1), "the first cycle");

        for (var round = 2; round <= 5; round++)
        {
            await AdvanceAsync(loop, Fifteen);
            await WaitUntilAsync(() => readers.All(reader => reader.Merges == round), $"round {round}");
        }

        // One read goes on while nothing else is due: the loop waits for it, and does not spin.
        readers[0].Holds = _ => true;
        await AdvanceAsync(loop, Fifteen);
        await WaitUntilAsync(() => readers[0].Running == 1 && readers.Skip(1).All(reader => reader.Merges == 6), "a read that waits");
        var looks = clock.Looks;
        await Task.Delay(1000, TestContext.Current.CancellationToken);
        var looksInASecond = clock.Looks - looks;
        readers[0].Let(10);
        await StopAsync(run, stop);

        Assert.True(concurrency.MaxTotal <= 3, $"{concurrency.MaxTotal} reads ran at once.");
        Assert.All(concurrency.MaxPerGroup.Values, most => Assert.True(most <= 2, $"{most} reads went to one box at once."));
        Assert.True(looksInASecond < 2000, $"The loop looked at the clock {looksInASecond} times in a second.");
    }

    [Fact]
    public void WrongSettings_AreRefusedAtTheStart()
    {
        var view = new Reader("view", "dealer");
        var withoutTakeOver = Gate("a");
        withoutTakeOver = new SnapshotWriteGateOptions
        {
            ConnectionString = withoutTakeOver.ConnectionString,
            GateName = withoutTakeOver.GateName,
            AcquireLease = withoutTakeOver.AcquireLease,
        };

        var keep = Assert.Throws<InvalidOperationException>(() => Loop([view.Source(Fifteen, between: false)], withoutTakeOver));
        Assert.Contains("TakeOverAfter", keep.Message, StringComparison.Ordinal);

        var between = Assert.Throws<InvalidOperationException>(
            () => Loop([view.Source(Fifteen, between: true)], Gate("a"), keepGate: false));
        Assert.Contains("'view'", between.Message, StringComparison.Ordinal);

        var fetch = Assert.Throws<ArgumentException>(() => new SourceRegistry(
        [
            new SnapshotSource
            {
                Key = "file",
                RecordIdentity = SourceRecordIdentityDescriptor.LogicalKey("Code"),
                Table = new SnapshotTableDefinition("T_file", [new SnapshotColumn("Code", "VARCHAR")]),
                Cadence = Fifteen,
                Ingest = _ => throw new InvalidOperationException("Not called."),
                ReadBetweenCycles = true,
            },
        ]));
        Assert.Contains("only a source with Fetch", fetch.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASourceThatPublishesWhenChanged_IsPublishedByTheCycleThatMergesItsRead(bool between)
    {
        // Every read brings a new quantity. The publish cadence is five minutes.
        var log = new Reader("log", group: null);
        using var loop = Loop([log.Source(TimeSpan.FromMinutes(1), between, publishWhenChanged: true)], Gate("a"));
        var (run, stop) = Start(loop);

        for (var minute = 1; minute <= 3; minute++)
        {
            await WaitUntilAsync(() => log.Merges == minute && Publishes() == minute && IsClean(), $"publish {minute}");
            await AdvanceAsync(loop, TimeSpan.FromMinutes(1));
        }

        await StopAsync(run, stop);

        int Publishes() => events.Count(entry => entry.Message.StartsWith("Published", StringComparison.Ordinal));
    }

    // ---- Helpers ----------------------------------------------------------------------------------------

    private bool IsClean() => blob.Marker.State == WriteGateMarkerState.Clean;

    private SnapshotWriteGateOptions Gate(string process, Func<bool>? allowed = null) => new()
    {
        ConnectionString = "UseDevelopmentStorage=true",
        GateName = "gate",
        RenewInterval = TimeSpan.FromMilliseconds(50),
        TakeOverAfter = TimeSpan.FromMinutes(5),
        ProcessTag = $"{root}/{process}",
        AcquireLease = _ => Task.FromResult(allowed?.Invoke() != false && blob.TryLease() is { } session
            ? new AcquiredWriteGateLease(session, blob.IsNew ? blob.ETag : null)
            : null),
    };

    private SnapshotAgentLoop Loop(
        IReadOnlyList<SnapshotSource> sources, SnapshotWriteGateOptions? gate, int degree = 4, bool keepGate = true) =>
        new(new SnapshotAgentOptions
        {
            Registry = new SourceRegistry(sources),
            WriteDatabasePath = Path.Combine(root, "write.duckdb"),
            PublishDirectory = Path.Combine(root, "publish"),
            SnapshotName = "keep-gate-test",
            PublishCadence = TimeSpan.FromMinutes(5),
            WriteGate = gate,
            KeepGate = keepGate && gate is not null,
            IngestDegree = degree,
            IngestMaxPerConcurrencyGroup = 2,
            TimeProvider = clock,
            MaxIdleWait = TimeSpan.FromMilliseconds(20),
            GateRetryWait = TimeSpan.FromMilliseconds(20),
            ReadTimeLimit = TimeSpan.FromMinutes(30),
            ReadStopWait = TimeSpan.FromMilliseconds(500),
            OnEvent = events.Enqueue,
        }, cosmosClient: null);

    private static (Task Run, CancellationTokenSource Stop) Start(SnapshotAgentLoop loop)
    {
        var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        return (Task.Run(() => loop.RunAsync(stop.Token)), stop);
    }

    private static async Task StopAsync(Task run, CancellationTokenSource stop)
    {
        stop.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        stop.Dispose();
    }

    private async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline,
                $"Not reached within 20 seconds: {what}. Events: {string.Join(" | ", events.Select(entry => entry.Message))}");
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>
    /// Moves the clock of the schedule once the loop has gone round twice more, so the cycle that ran when the test saw
    /// its result has ended and no cycle reads the clock while it moves.
    /// </summary>
    private async Task AdvanceAsync(SnapshotAgentLoop loop, TimeSpan by)
    {
        await TwoMorePassesAsync(loop);
        clock.Advance(by);
    }

    private async Task TwoMorePassesAsync(SnapshotAgentLoop loop)
    {
        var passes = loop.PassesEnded;
        await WaitUntilAsync(() => loop.PassesEnded >= passes + 2, "two more passes of the loop");
    }

    /// <summary>The outcomes in <c>meta.FetchRuns</c>, sorted. Only after the loop has stopped: the store is not thread-safe.</summary>
    private static string? Outcomes(SnapshotAgentLoop loop) =>
        loop.Store!.ExecuteScalar("SELECT string_agg(DISTINCT \"Outcome\", ',' ORDER BY \"Outcome\") FROM meta.FetchRuns") as string;

    private static long Count(SnapshotAgentLoop loop, string sql) => Convert.ToInt64(loop.Store!.ExecuteScalar(sql));

    private static SnapshotMergeResult MergeOneRow(SnapshotStore store, SnapshotTableDefinition table, string key, int quantity)
    {
        var staging = store.CreateStagingTable(table);
        store.Execute(
            $"""
            INSERT INTO {staging.QualifiedName} ("Code", "Quantity", "_PrimaryKey", "_RowHash", "_SourceModified")
            SELECT "Code", "Quantity", 'R1', {RowHash.Expression(["Code", "Quantity"])}, NULL
            FROM (SELECT ? AS "Code", ? AS "Quantity")
            """,
            key, quantity);
        return SnapshotMerge.Execute(store, table, staging, new SnapshotMergeOptions { Source = key, DeletesEnabled = true });
    }

    /// <summary>The clock of the schedule, which the test moves. Its timers are real, so the loop's short waits end.</summary>
    private sealed class ScheduleClock : TimeProvider
    {
        private long ticks = new DateTimeOffset(2026, 8, 1, 12, 0, 0, TimeSpan.Zero).UtcTicks;
        private long looks;

        /// <summary>How often the time was asked for: a loop that spins asks very often.</summary>
        public long Looks => Interlocked.Read(ref looks);

        public override DateTimeOffset GetUtcNow()
        {
            Interlocked.Increment(ref looks);
            return new DateTimeOffset(Interlocked.Read(ref ticks), TimeSpan.Zero);
        }

        public void Advance(TimeSpan by) => Interlocked.Add(ref ticks, by.Ticks);
    }

    /// <summary>How many reads ran at once, in all and per group.</summary>
    private sealed class Concurrency
    {
        private readonly object sync = new();
        private readonly Dictionary<string, int> now = [];
        private int total;

        public int MaxTotal { get; private set; }
        public Dictionary<string, int> MaxPerGroup { get; } = [];

        public void Enter(string group)
        {
            lock (sync)
            {
                MaxTotal = Math.Max(MaxTotal, ++total);
                now[group] = now.GetValueOrDefault(group) + 1;
                MaxPerGroup[group] = Math.Max(MaxPerGroup.GetValueOrDefault(group), now[group]);
            }
        }

        public void Leave(string group)
        {
            lock (sync)
            {
                total--;
                now[group]--;
            }
        }
    }

    /// <summary>A source of one row whose reads the test can hold, count and watch.</summary>
    private sealed class Reader(string key, string? group)
    {
        private readonly SemaphoreSlim release = new(0);
        private int reads;
        private int merges;
        private int running;

        public int Reads => Volatile.Read(ref reads);
        public int Merges => Volatile.Read(ref merges);
        public int Running => Volatile.Read(ref running);

        /// <summary>Which reads wait for <see cref="Let"/>, by number: the first is 1.</summary>
        public Func<int, bool> Holds { get; set; } = _ => false;

        /// <summary>A held read that goes on waiting after a cancel, like a driver that does not answer.</summary>
        public bool IgnoresCancel { get; init; }

        public TimeSpan ReadTime { get; init; }
        public CancellationToken LastToken { get; private set; }

        /// <summary>Runs in each merge, on the cycle's thread, while the cycle holds the gate.</summary>
        public Action? DuringTheMerge { get; init; }

        public void Let(int reads = 1) => release.Release(reads);

        public SnapshotSource Source(
            TimeSpan cadence, bool between, Concurrency? concurrency = null, bool publishWhenChanged = false)
        {
            var table = new SnapshotTableDefinition($"T_{key}",
                [new SnapshotColumn("Code", "VARCHAR"), new SnapshotColumn("Quantity", "INTEGER")]);
            return new SnapshotSource
            {
                Key = key,
                RecordIdentity = SourceRecordIdentityDescriptor.LogicalKey("Code"),
                Table = table,
                Cadence = cadence,
                ConcurrencyGroup = group,
                ReadBetweenCycles = between,
                PublishWhenChanged = publishWhenChanged,
                Fetch = context =>
                {
                    var number = Interlocked.Increment(ref reads);
                    LastToken = context.CancellationToken;
                    Interlocked.Increment(ref running);
                    concurrency?.Enter(group ?? key);
                    try
                    {
                        if (Holds(number))
                        {
                            if (IgnoresCancel)
                                release.Wait();
                            else
                                release.Wait(context.CancellationToken);
                        }
                        else if (ReadTime > TimeSpan.Zero)
                        {
                            Thread.Sleep(ReadTime);
                        }

                        return SnapshotSourceFetch.Staged(1, drain =>
                        {
                            DuringTheMerge?.Invoke();
                            Interlocked.Increment(ref merges);
                            return MergeOneRow(drain.Store, table, key, number);
                        });
                    }
                    finally
                    {
                        concurrency?.Leave(group ?? key);
                        Interlocked.Decrement(ref running);
                    }
                },
            };
        }
    }
}
