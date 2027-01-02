using Azure;
using Xunit;

namespace ShiftSoftware.ADP.Hawta.Tests;

/// <summary>
/// A holder ends without handing the gate back, and the next process goes on by itself
/// (<see cref="SnapshotWriteGateOptions.TakeOverAfter"/>). Also a lease that a process keeps between its
/// cycles. The gate blob here is in memory, with Azure's lease rules and a clock that the test moves.
/// </summary>
public sealed class SnapshotWriteGateTakeOverTests
{
    private static readonly TimeSpan FiveMinutes = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    private readonly string gateName = $"gate-{Guid.NewGuid():N}";
    private readonly ManualClock clock = new();
    private readonly GateBlob blob;

    public SnapshotWriteGateTakeOverTests() => blob = new GateBlob(clock);

    /// <summary>The gate as one process sees it. Each tag has a memory of its own, like a process has.</summary>
    private SnapshotWriteGateOptions Process(string tag, TimeSpan? takeOverAfter = null, int maxTakeBacks = 3) => new()
    {
        ConnectionString = "UseDevelopmentStorage=true",
        GateName = gateName,
        TakeOverAfter = takeOverAfter ?? FiveMinutes,
        MaxSelfRecoveriesInARow = maxTakeBacks,
        TimeProvider = clock,
        ProcessTag = tag,
    };

    /// <summary>The cleanup job of a host: the same gate, without the right to take over.</summary>
    private SnapshotWriteGateOptions WithoutTakeOver(string tag) => new()
    {
        ConnectionString = "UseDevelopmentStorage=true",
        GateName = gateName,
        TimeProvider = clock,
        ProcessTag = tag,
    };

    private async Task<WriteGateLease> AcquireAsync(SnapshotWriteGateOptions options, bool kept = false)
    {
        var started = clock.GetTimestamp();
        var session = blob.TryLease();
        Assert.NotNull(session);
        return await SnapshotWriteGate.ActivateAcquiredLeaseAsync(
            session, options, started, blob.IsNew ? blob.ETag : null, TestContext.Current.CancellationToken, kept);
    }

    private async Task<SnapshotWriteGateRecoveryRequiredException> RefusedAsync(SnapshotWriteGateOptions options) =>
        await Assert.ThrowsAsync<SnapshotWriteGateRecoveryRequiredException>(() => AcquireAsync(options));

    /// <summary>A process takes the gate and ends in the middle of its work. Azure frees the lease a minute later.</summary>
    private async Task<WriteGateLease> EndSilentlyAsync(SnapshotWriteGateOptions options)
    {
        var lease = await AcquireAsync(options);
        blob.StopRenewing();
        clock.Advance(TimeSpan.FromSeconds(61));
        return lease;
    }

    /// <summary>Asks like a loop does, until the gate is taken over, and returns the new holder.</summary>
    private async Task<WriteGateLease> TakeOverAsync(SnapshotWriteGateOptions options)
    {
        Assert.Equal(SnapshotWriteGateFailureKind.WaitingToTakeOver, (await RefusedAsync(options)).Kind);
        clock.Advance(FiveMinutes);
        return await AcquireAsync(options);
    }

    [Fact]
    public async Task TheNextProcessTakesOver_After5Minutes_AndNotBefore()
    {
        var ended = await EndSilentlyAsync(Process("old"));
        var lastSignOfLife = blob.Marker.UpdatedAtUtc!.Value;

        var waiting = await RefusedAsync(Process("new"));
        Assert.Equal(SnapshotWriteGateFailureKind.WaitingToTakeOver, waiting.Kind);
        Assert.Equal(ended.HolderId, waiting.RecordedHolderId);

        clock.Advance(FiveMinutes - Second);
        Assert.Equal(SnapshotWriteGateFailureKind.WaitingToTakeOver, (await RefusedAsync(Process("new"))).Kind);
        Assert.Equal(ended.HolderId, blob.Marker.HolderId);
        Assert.False(blob.IsLeased); // a waiting process gives the lease back each time

        clock.Advance(Second);
        var successor = await AcquireAsync(Process("new"));

        Assert.True(successor.TookOver);
        Assert.False(successor.Recovered);
        Assert.Equal(ended.HolderId, successor.PreviousHolderId);
        Assert.Equal(WriteGateMarkerState.Active, blob.Marker.State);
        Assert.Equal([lastSignOfLife], blob.Marker.SilentEnds);
        await successor.DisposeAsync();
    }

    [Fact]
    public async Task TheWaitStartsAgain_WhenTheMarkerChanged()
    {
        await EndSilentlyAsync(Process("first"));
        await RefusedAsync(Process("slow"));
        clock.Advance(TimeSpan.FromMinutes(4));

        // Another process takes over meanwhile, and it ends silently too.
        blob.Marker = blob.Marker with { HolderId = "second", UpdatedAtUtc = clock.GetUtcNow() };
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(SnapshotWriteGateFailureKind.WaitingToTakeOver, (await RefusedAsync(Process("slow"))).Kind);

        clock.Advance(FiveMinutes - Second);
        Assert.Equal(SnapshotWriteGateFailureKind.WaitingToTakeOver, (await RefusedAsync(Process("slow"))).Kind);
        clock.Advance(Second);
        var successor = await AcquireAsync(Process("slow"));
        Assert.Equal("second", successor.PreviousHolderId);
        await successor.DisposeAsync();
    }

    [Fact]
    public async Task TwoWaitingProcesses_DoNotDelayEachOther_AndOnlyOneTakesOver()
    {
        await EndSilentlyAsync(Process("old"));

        // Both ask every 30 seconds, as two loops do. Each takes the free lease for a moment.
        for (var asked = TimeSpan.Zero; asked < FiveMinutes; asked += TimeSpan.FromSeconds(30))
        {
            Assert.Equal(SnapshotWriteGateFailureKind.WaitingToTakeOver, (await RefusedAsync(Process("one"))).Kind);
            Assert.Equal(SnapshotWriteGateFailureKind.WaitingToTakeOver, (await RefusedAsync(Process("two"))).Kind);
            clock.Advance(TimeSpan.FromSeconds(30));
        }

        var winner = await AcquireAsync(Process("two"));
        Assert.True(winner.TookOver);
        Assert.Null(blob.TryLease()); // held, so the other one gets no answer from the marker
        await winner.DisposeAsync();

        var next = await AcquireAsync(Process("one"));
        Assert.False(next.TookOver);
        Assert.Single(blob.Marker.SilentEnds!);
        await next.DisposeAsync();
    }

    [Fact]
    public async Task EveryMarkerCarriesTheSilentEnds_ForTwentyFourHours()
    {
        await EndSilentlyAsync(Process("old"));
        var ended = blob.Marker.UpdatedAtUtc!.Value;
        await (await TakeOverAsync(Process("new"))).DisposeAsync();
        Assert.Equal(WriteGateMarkerState.Clean, blob.Marker.State);
        Assert.Equal([ended], blob.Marker.SilentEnds);

        // A holder that may not take over carries the list too.
        await (await AcquireAsync(WithoutTakeOver("cleanup"))).DisposeAsync();
        Assert.Equal([ended], blob.Marker.SilentEnds);

        clock.Advance(TimeSpan.FromHours(24));
        await (await AcquireAsync(Process("new"))).DisposeAsync();
        Assert.Null(blob.Marker.SilentEnds);
        Assert.DoesNotContain("silentEnds", blob.Content.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheFifthSilentEndWithin24Hours_StopsTheTakingOver_UntilAPersonDeletesTheMarker()
    {
        await EndSilentlyAsync(Process("p0"));
        for (var ended = 1; ended < 5; ended++)
        {
            var successor = await TakeOverAsync(Process($"p{ended}"));
            Assert.Equal(ended, blob.Marker.SilentEnds!.Count);
            blob.StopRenewing();
            clock.Advance(TimeSpan.FromHours(1));
        }

        var refusal = await RefusedAsync(Process("next"));
        Assert.Equal(SnapshotWriteGateFailureKind.UncleanTakeover, refusal.Kind);
        Assert.Contains("silent end number 5", refusal.Message, StringComparison.Ordinal);

        // Nobody writes while it is stopped, so the count stays however long nobody looks.
        clock.Advance(TimeSpan.FromDays(3));
        Assert.Equal(SnapshotWriteGateFailureKind.UncleanTakeover, (await RefusedAsync(Process("next"))).Kind);

        blob.Delete();
        var afterReset = await AcquireAsync(Process("next"));
        Assert.False(afterReset.TookOver);
        Assert.Null(afterReset.PreviousHolderId);
        Assert.Null(blob.Marker.SilentEnds);
        await afterReset.DisposeAsync();
    }

    [Fact]
    public async Task SilentEndsThatAreFarApart_DoNotStopTheTakingOver()
    {
        await EndSilentlyAsync(Process("p0"));
        for (var ended = 1; ended < 12; ended++)
        {
            var successor = await TakeOverAsync(Process($"p{ended}"));
            Assert.True(successor.TookOver);
            blob.StopRenewing();
            clock.Advance(TimeSpan.FromHours(8));
        }
    }

    [Fact]
    public async Task WithoutTheOption_NobodyTakesOver()
    {
        var ended = await EndSilentlyAsync(Process("old"));
        for (var hour = 0; hour < 3; hour++)
        {
            var refusal = await RefusedAsync(WithoutTakeOver("cleanup"));
            Assert.Equal(SnapshotWriteGateFailureKind.UncleanTakeover, refusal.Kind);
            clock.Advance(TimeSpan.FromHours(1));
        }

        Assert.Equal(ended.HolderId, blob.Marker.HolderId);
    }

    [Fact]
    public async Task ATakeOverWithoutAnAnswer_ThatLanded_IsAccepted_AndCountsOnce()
    {
        var ended = await EndSilentlyAsync(Process("old"));
        await RefusedAsync(Process("new"));
        clock.Advance(FiveMinutes);

        blob.LoseTheNextWriteAnswer = true;
        Assert.Equal(SnapshotWriteGateFailureKind.ActiveMarkerUnconfirmed, (await RefusedAsync(Process("new"))).Kind);
        Assert.NotEqual(ended.HolderId, blob.Marker.HolderId);
        clock.Advance(TimeSpan.FromSeconds(61)); // its lease was not given back

        var accepted = await AcquireAsync(Process("new"));
        Assert.True(accepted.TookOver);
        Assert.Equal(ended.HolderId, accepted.PreviousHolderId); // nobody worked under the marker without an answer
        Assert.Single(blob.Marker.SilentEnds!);
        await accepted.DisposeAsync();
    }

    [Fact]
    public async Task ATakeOverWithoutAnAnswer_ThatLanded_IsAccepted_AlsoWhenTakeBacksAreOff()
    {
        var ended = await EndSilentlyAsync(Process("old", maxTakeBacks: 0));
        await RefusedAsync(Process("new", maxTakeBacks: 0));
        clock.Advance(FiveMinutes);

        blob.LoseTheNextWriteAnswer = true;
        Assert.Equal(SnapshotWriteGateFailureKind.ActiveMarkerUnconfirmed, (await RefusedAsync(Process("new", maxTakeBacks: 0))).Kind);
        clock.Advance(TimeSpan.FromSeconds(61));

        var accepted = await AcquireAsync(Process("new", maxTakeBacks: 0));
        Assert.True(accepted.TookOver);
        Assert.Equal(ended.HolderId, accepted.PreviousHolderId);
        Assert.Single(blob.Marker.SilentEnds!);
        await accepted.DisposeAsync();
    }

    [Fact]
    public async Task AProcessThatMayNotTakeItsOwnGateBackAnyMore_WaitsLikeEveryOther()
    {
        var process = Process("same", maxTakeBacks: 1);
        var lease = await AcquireAsync(process);
        for (var stop = 0; stop < 2; stop++)
        {
            Assert.True(lease.ConfirmWorkStopped());
            blob.FailTheNextWrite = true;
            await Assert.ThrowsAsync<SnapshotWriteGateRecoveryRequiredException>(async () => await lease.DisposeAsync());
            clock.Advance(TimeSpan.FromSeconds(61));

            if (stop == 0)
            {
                lease = await AcquireAsync(process);
                Assert.True(lease.Recovered);
                Assert.Null(blob.Marker.SilentEnds); // taking back is not a silent end
            }
        }

        var successor = await TakeOverAsync(process);
        Assert.True(successor.TookOver);
        Assert.Equal(lease.HolderId, successor.PreviousHolderId); // its own: no other process has worked
        Assert.Single(blob.Marker.SilentEnds!);
        await successor.DisposeAsync();
    }

    [Fact]
    public async Task AWaitBelow5Minutes_AndACountBelow1_AreRefused()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => SnapshotWriteGate.TryAcquireAsync(
            Process("p", FiveMinutes - Second), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentException>(() => SnapshotWriteGate.TryAcquireAsync(new SnapshotWriteGateOptions
        {
            ConnectionString = "UseDevelopmentStorage=true",
            GateName = gateName,
            TakeOverAfter = FiveMinutes,
            MaxSilentEndsIn24Hours = 0,
        }, TestContext.Current.CancellationToken));
    }

    // ---- The holder notices by itself that it lost the gate ----------------------------------------

    [Fact]
    public async Task WithTheOption_TheLossIsSignalled45SecondsAfterTheLastRenewal_AlsoWhenNobodyAsks()
    {
        var lease = await AcquireAsync(Process("p"));
        clock.Advance(TimeSpan.FromSeconds(44));
        Assert.False(lease.LostToken.IsCancellationRequested);
        clock.Advance(Second);
        Assert.True(lease.LostToken.IsCancellationRequested);

        clock.Advance(TimeSpan.FromSeconds(16));
        blob.Delete();
        var today = await AcquireAsync(WithoutTakeOver("cleanup"));
        clock.Advance(TimeSpan.FromMinutes(10));
        Assert.False(today.LostToken.IsCancellationRequested);
        Assert.Throws<OperationCanceledException>(today.EnsureOwnership);
    }

    [Fact]
    public void ARenewalMovesTheSignal()
    {
        using var fence = new LeaseOwnershipFence(
            clock, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(15), clock.GetTimestamp(), loseWhenExpired: true);
        clock.Advance(TimeSpan.FromSeconds(30));
        fence.Confirm(clock.GetTimestamp());
        clock.Advance(TimeSpan.FromSeconds(44));
        Assert.False(fence.LostToken.IsCancellationRequested);
        clock.Advance(Second);
        Assert.True(fence.LostToken.IsCancellationRequested);
    }

    // ---- One process keeps the lease between its cycles --------------------------------------------

    [Fact]
    public async Task AKeptLease_WritesActiveAndCleanAroundEachCycle_UnderOneHolder()
    {
        var lease = await AcquireAsync(Process("p"), kept: true);
        Assert.Equal(WriteGateMarkerState.Active, blob.Marker.State);

        for (var cycle = 0; cycle < 3; cycle++)
        {
            Assert.Null(await lease.EndWorkAsync());
            Assert.Equal(WriteGateMarkerState.Clean, blob.Marker.State);
            Assert.True(blob.IsLeased);
            await lease.BeginWorkAsync(TestContext.Current.CancellationToken);
            Assert.Equal(WriteGateMarkerState.Active, blob.Marker.State);
            Assert.Equal(lease.HolderId, blob.Marker.HolderId);
        }

        await lease.EndWorkAsync();
        await lease.DisposeAsync();
        Assert.False(blob.IsLeased);
        Assert.Equal(WriteGateMarkerState.Clean, blob.Marker.State);
        Assert.Equal(WriteGateHandoffOutcome.Clean, lease.Handoff!.Outcome);
    }

    [Fact]
    public async Task ALateClean_OfOneCycle_CannotLandInTheNext()
    {
        var lease = await AcquireAsync(Process("p"), kept: true);
        blob.HoldTheNextWrite();
        var end = lease.EndWorkAsync();
        Assert.NotNull(await end); // no answer within the limit: the marker may or may not be clean
        Assert.False(lease.MarkerIsClean);

        await lease.BeginWorkAsync(TestContext.Current.CancellationToken);
        blob.LetTheHeldWriteArrive();

        Assert.Equal(WriteGateMarkerState.Active, blob.Marker.State);
        Assert.Null(await lease.EndWorkAsync());
        await lease.DisposeAsync();
    }

    /// <summary>
    /// The process is told to stop while it writes the marker active for its next cycle. It stops waiting for the
    /// answer, but the write is still on its way, and it lands between the read and the write of the hand-off.
    /// </summary>
    [Fact]
    public async Task AStopDuringTheActiveWrite_StillHandsTheGateBack()
    {
        var lease = await AcquireAsync(Process("p"), kept: true);
        Assert.Null(await lease.EndWorkAsync());
        blob.HoldTheNextWrite();
        await Assert.ThrowsAsync<TimeoutException>(() => lease.BeginWorkAsync(TestContext.Current.CancellationToken));

        blob.LetTheHeldWriteArriveAfterTheNextRead();
        await lease.DisposeAsync();

        Assert.Equal(WriteGateHandoffOutcome.Clean, lease.Handoff!.Outcome);
        Assert.Equal(WriteGateMarkerState.Clean, blob.Marker.State);
        Assert.False(blob.IsLeased);
        var next = await AcquireAsync(Process("next")); // and the next process does not wait
        Assert.False(next.TookOver);
        await next.DisposeAsync();
    }

    /// <summary>The storage client sends a write again when its answer is lost. The second one is then refused.</summary>
    [Fact]
    public async Task AWriteThatLanded_ButIsAnsweredWithRefused_IsReadAndWrittenAgain()
    {
        var lease = await AcquireAsync(Process("p"), kept: true);
        blob.RefuseTheNextWriteAfterItLanded = true;
        Assert.Null(await lease.EndWorkAsync());
        Assert.True(lease.MarkerIsClean);
        Assert.Equal(WriteGateMarkerState.Clean, blob.Marker.State);
        await lease.DisposeAsync();
        Assert.False(blob.IsLeased);
    }

    [Fact]
    public async Task AStopWithTwoLostAnswersInARow_StillHandsTheGateBack()
    {
        var lease = await AcquireAsync(Process("p"), kept: true);
        Assert.Null(await lease.EndWorkAsync());
        blob.HoldTheNextWrite();
        await Assert.ThrowsAsync<TimeoutException>(() => lease.BeginWorkAsync(TestContext.Current.CancellationToken));

        blob.LetTheHeldWriteArriveAfterTheNextRead(); // the late "active" write refuses the first "clean" one,
        blob.RefuseTheNextWriteAfterItLanded = true;  // and the second one lands without its answer
        await lease.DisposeAsync();

        Assert.Equal(WriteGateHandoffOutcome.Clean, lease.Handoff!.Outcome);
        Assert.Equal(WriteGateMarkerState.Clean, blob.Marker.State);
        Assert.False(blob.IsLeased);
    }

    [Fact]
    public async Task ARefusedWrite_OverAMarkerOfSomeoneElse_IsNotTriedAgain()
    {
        var lease = await AcquireAsync(Process("p"), kept: true);
        var stranger = WriteGateMarkerCodec.Parse(WriteGateMarkerCodec.Active("stranger", clock.GetUtcNow()));
        blob.Marker = stranger;

        Assert.NotNull(await lease.EndWorkAsync());

        Assert.False(lease.MarkerIsClean);
        Assert.Equal("stranger", blob.Marker.HolderId);
        Assert.Equal(WriteGateMarkerState.Active, blob.Marker.State);
        await Assert.ThrowsAsync<SnapshotWriteGateRecoveryRequiredException>(async () => await lease.DisposeAsync());
        Assert.Equal("stranger", blob.Marker.HolderId);
    }

    [Fact]
    public async Task AProcessThatLostItsLease_CannotBeginACycle()
    {
        var lease = await AcquireAsync(Process("asleep"), kept: true);
        await lease.EndWorkAsync();
        blob.StopRenewing();
        clock.Advance(TimeSpan.FromMinutes(2));
        var other = await AcquireAsync(Process("awake"));
        Assert.False(other.TookOver); // stopped between two cycles: the marker was clean, so nobody had to wait

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => lease.BeginWorkAsync(TestContext.Current.CancellationToken));
        Assert.Equal(other.HolderId, blob.Marker.HolderId);

        await lease.DisposeAsync(); // and its end changes nothing
        Assert.Equal(other.HolderId, blob.Marker.HolderId);
        Assert.True(blob.IsLeased);
        await other.DisposeAsync();
    }

    [Fact]
    public async Task AKeptLease_TriesAFailedRenewalAgain_AndAnOrdinaryOneGivesUp()
    {
        SnapshotWriteGateOptions Quick(string tag) => new()
        {
            ConnectionString = "UseDevelopmentStorage=true",
            GateName = gateName,
            LeaseDuration = TimeSpan.FromSeconds(60),
            RenewInterval = TimeSpan.FromMilliseconds(20),
            ProcessTag = tag,
        };

        blob.FailRenewals(3);
        var kept = await AcquireAsync(Quick("kept"), kept: true);
        await WaitUntilAsync(() => blob.Renewals > 5);
        Assert.False(kept.LostToken.IsCancellationRequested);
        await kept.EndWorkAsync();
        await kept.DisposeAsync();

        blob.FailRenewals(1);
        var ordinary = await AcquireAsync(Quick("ordinary"));
        await WaitUntilAsync(() => ordinary.LostToken.IsCancellationRequested);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var tries = 0; !condition(); tries++)
        {
            Assert.True(tries < 500, "The condition was not reached within 5 seconds.");
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>A clock that the test moves, with the timers that the gate's fence makes.</summary>
    private sealed class ManualClock : TimeProvider
    {
        private readonly List<ManualTimer> timers = [];
        private DateTimeOffset now = new(2026, 12, 8, 5, 35, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => now;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => now.Ticks;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, () => callback(state));
            timer.Change(dueTime, period);
            timers.Add(timer);
            return timer;
        }

        public void Advance(TimeSpan by)
        {
            now += by;
            foreach (var timer in timers.Where(timer => timer.DueAt <= now).ToList())
            {
                timer.DueAt = null;
                timer.Fire();
            }
        }

        private sealed class ManualTimer(ManualClock clock, Action fire) : ITimer
        {
            public DateTimeOffset? DueAt { get; set; }
            public Action Fire => fire;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                DueAt = dueTime == Timeout.InfiniteTimeSpan ? null : clock.now + dueTime;
                return true;
            }

            public void Dispose() => DueAt = null;

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
