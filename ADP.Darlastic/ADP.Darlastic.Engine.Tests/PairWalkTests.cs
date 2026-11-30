using System.Collections;
using System.Collections.Concurrent;
using ShiftSoftware.ADP.Darlastic.Engine;
using ShiftSoftware.ADP.Darlastic.Shared;
using Xunit;

namespace ShiftSoftware.ADP.Darlastic.Engine.Tests;

/// <summary>
/// The pair walk on several threads (<see cref="PairWalkOptions"/>): it builds exactly what one thread builds, on the
/// suite's corpora, with stages and grains small enough that a handful of records crosses stage and thread
/// boundaries; every thread scores under the run's settings; a failure reaches the caller; and the table that keeps
/// the walk's first meetings of each pair.
/// </summary>
public class PairWalkTests
{
    private static readonly PairWalkOptions OneThread = new() { MaxDegreeOfParallelism = 1 };

    private static readonly PairWalkOptions[] Split =
    [
        new() { MaxDegreeOfParallelism = 4, StagePairs = 3, Grain = 1 },
        new() { MaxDegreeOfParallelism = 3, StagePairs = 2, Grain = 1 },
        new() { MaxDegreeOfParallelism = 2, StagePairs = 5, Grain = 2 },
        new() { MaxDegreeOfParallelism = 4, StagePairs = 1, Grain = 1 },
        new() { StagePairs = 7, Grain = 1 },
    ];

    private static long Key(int a, int b) => ((long)a << 32) | (uint)b;

    private static RealMatcher.BlockingResult OneBlock(int n) => new() { Blocks = [[.. Enumerable.Range(0, n)]] };

    private static RealRecord Rec(int idx, string id, string name, string phone, string? given = null, string? family = null) =>
        new(idx, "src", id, name, name, [phone], [], null, null, GivenName: given, FamilyName: family);

    /// <summary>The engine's defaults, or rules that defer every merge behind the matcher's cannot-links.</summary>
    private static MatchSettings Rules(bool conflictAware) => conflictAware
        ? MatchSettings.Defaults with { StructuredNames = true, DistinctGivenNames = true, ConflictAwareClustering = true }
        : MatchSettings.Defaults;

    private static List<RealRecord> Corpus(string name) => name switch
    {
        "golden-reasons" => GoldenReasonTests.Corpus(),
        "steward-replay" => StewardReplayTests.Corpus(),
        "bridge" => NameStructureRulesTests.BridgeCorpus(),
        _ => [.. GoldenReasonTests.Corpus().Concat(StewardReplayTests.Corpus()).Concat(NameStructureRulesTests.BridgeCorpus())
            .Select((r, i) => r with { Idx = i })],
    };

    private static RealMatcher.BlockingResult Blocks(string name, List<RealRecord> recs)
    {
        var all = Enumerable.Range(0, recs.Count).ToList();
        return name switch
        {
            "one-block" => OneBlock(recs.Count),
            "built" => RealMatcher.BuildBlocks(recs),
            // Pairs met again in later blocks, in another order, and a record listed twice in one block.
            _ => new()
            {
                Blocks = [[.. all.Where(i => i % 2 == 0)], [.. Enumerable.Reverse(all)], [.. all.Where(i => i % 2 == 1)], all, [1, 0, 1]],
            },
        };
    }

    /// <summary>Verdicts on the steward-replay records when the corpus has them: a band pair and an auto-merge pair
    /// called different, and a pair called the same.</summary>
    private static StewardConstraints? Verdicts(List<RealRecord> recs)
    {
        RealRecord? R(string id) => recs.FirstOrDefault(r => r.SourceSystem is "dms" or "crm" or "app" && r.SourceRecordId == id);
        if (R("sib-a") is not { } sibA || R("sib-b") is not { } sibB || R("chain-c") is not { } chainC
            || R("chain-d") is not { } chainD || R("bridge") is not { } bridge) return null;
        var c = new StewardConstraints();
        c.Add(StewardVerdict.Separate, Merge.PairKey(sibA, sibB));
        c.Add(StewardVerdict.Separate, Merge.PairKey(chainC, chainD));
        c.Add(StewardVerdict.Merge, Merge.PairKey(sibA, bridge));
        return c;
    }

    private static Merge.Result Cluster(List<RealRecord> recs, RealMatcher.BlockingResult blocks, MatchSettings settings,
        StewardConstraints? verdicts, int catalogCap, PairWalkOptions walk)
    {
        using (settings.Use())
            return Merge.ClusterFromBlocks(recs, blocks, 0.90, verdicts, catalogCap, perGoldenEvidence: true, pairWalk: walk);
    }

    private static void AssertSameResult(Merge.Result expected, Merge.Result actual)
    {
        Assert.Equal(expected.Parent, actual.Parent);
        Assert.Equal(expected.AutoMergeEdgeList, actual.AutoMergeEdgeList);
        Assert.Equal(expected.StewardPairs, actual.StewardPairs);
        Assert.Equal(expected.Catalog, actual.Catalog);
        Assert.Equal(expected.CategoryCounts.OrderBy(kv => kv.Key), actual.CategoryCounts.OrderBy(kv => kv.Key));
        Assert.Equal(expected.RecordReasons, actual.RecordReasons);
        Assert.Equal(expected.ClusterSizeHistogram.OrderBy(kv => kv.Key), actual.ClusterSizeHistogram.OrderBy(kv => kv.Key));
        Assert.Equal((expected.IdentityCount, expected.MultiRecordIdentities, expected.AutoMergeEdges, expected.LargestCluster),
            (actual.IdentityCount, actual.MultiRecordIdentities, actual.AutoMergeEdges, actual.LargestCluster));
        Assert.Equal((expected.StewardForcedEdges, expected.StewardVetoedEdges, expected.StewardSuppressedPairs, expected.StewardUnmatchedConstraints),
            (actual.StewardForcedEdges, actual.StewardVetoedEdges, actual.StewardSuppressedPairs, actual.StewardUnmatchedConstraints));
        Assert.Equal((expected.CannotLinkPairs, expected.ConflictBlockedEdges, expected.CatalogCap),
            (actual.CannotLinkPairs, actual.ConflictBlockedEdges, actual.CatalogCap));
        Assert.Equal(expected.Settings, actual.Settings);
    }

    // ---------------------------------------------------------------- the walk

    public static TheoryData<string, string, bool> Cases()
    {
        var data = new TheoryData<string, string, bool>();
        foreach (var corpus in new[] { "golden-reasons", "steward-replay", "bridge", "all" })
            foreach (var blocks in new[] { "one-block", "built", "repeated" })
                foreach (var conflictAware in new[] { false, true })
                    data.Add(corpus, blocks, conflictAware);
        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void SeveralThreads_BuildExactlyWhatOneThreadBuilds(string corpus, string blocks, bool conflictAware)
    {
        var recs = Corpus(corpus);
        var settings = Rules(conflictAware);
        RealMatcher.BlockingResult blocking;
        using (settings.Use()) blocking = Blocks(blocks, recs);
        var verdicts = Verdicts(recs);

        // A cap of one makes the catalogue the first pair met per category: it shows any change of order.
        foreach (int catalogCap in new[] { Merge.DefaultCatalogCap, 1 })
        {
            var one = Cluster(recs, blocking, settings, verdicts, catalogCap, OneThread);
            Assert.NotEmpty(one.Catalog);
            foreach (var walk in Split)
                AssertSameResult(one, Cluster(recs, blocking, settings, verdicts, catalogCap, walk));
        }
    }

    [Fact]
    public void TheCorpora_ReachEveryPathOfTheWalk()
    {
        // So the comparison above covers each thing the walk does with a scored pair, under one rule set or the other.
        var recs = Corpus("all");
        var results = new[] { false, true }
            .Select(c => Cluster(recs, OneBlock(recs.Count), Rules(c), Verdicts(recs), Merge.DefaultCatalogCap, OneThread)).ToList();
        Assert.Contains(results, r => r.AutoMergeEdgeList.Count > 0 && r.StewardPairs.Count > 0);
        Assert.Contains(results, r => r.CannotLinkPairs > 0 && r.ConflictBlockedEdges > 0);
        Assert.Contains(results, r => r.StewardForcedEdges > 0);
        Assert.Contains(results, r => r.StewardVetoedEdges > 0);
        Assert.Contains(results, r => r.StewardSuppressedPairs > 0);
        Assert.Contains(results, r => r.RecordReasons!.Any(reasons => reasons != 0));
    }

    // ---------------------------------------------------------------- threads, settings, failures

    /// <summary>The records, and the settings each thread reads at its first read. Each reading thread waits there
    /// until <paramref name="threads"/> threads have arrived, so the stage is shared out for certain.</summary>
    private sealed class WatchedRecords(List<RealRecord> inner, int threads) : IReadOnlyList<RealRecord>
    {
        private readonly Barrier barrier = new(threads);
        public readonly ConcurrentDictionary<int, MatchSettings> SettingsByThread = new();

        public RealRecord this[int index]
        {
            get
            {
                if (SettingsByThread.TryAdd(Environment.CurrentManagedThreadId, MatchSettings.Current))
                    Assert.True(barrier.SignalAndWait(TimeSpan.FromSeconds(30)), "every scoring thread reads a record");
                return inner[index];
            }
        }

        public int Count => inner.Count;
        public IEnumerator<RealRecord> GetEnumerator() => inner.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Fact]
    public void EveryScoringThread_ScoresUnderTheRunsSettings_ThoughTheCallersContextDoesNotReachIt()
    {
        // Siblings on one family phone each: the tenant's attested names keep every pair apart, the defaults merge them.
        var tenant = MatchSettings.Defaults with
        {
            StructuredNames = true,
            StrictNameParts = true,
            EstablishedNameParts = new HashSet<string> { "dorvan", "dosvan", "quellmar" },
        };
        var siblings = new List<RealRecord>();
        for (int p = 0; p < 4; p++)
        {
            siblings.Add(Rec(2 * p, $"a{p}", "dorvan quellmar", $"77000010{p:D2}", given: "dorvan", family: "quellmar"));
            siblings.Add(Rec(2 * p + 1, $"b{p}", "dosvan quellmar", $"77000010{p:D2}", given: "dosvan", family: "quellmar"));
        }
        var blocks = new RealMatcher.BlockingResult { Blocks = [.. Enumerable.Range(0, 4).Select(p => new List<int> { 2 * p, 2 * p + 1 })] };
        var watched = new WatchedRecords(siblings, threads: 4);

        Merge.Result split, one, defaults;
        using (tenant.Use())
        {
            using (ExecutionContext.SuppressFlow())
                split = Merge.ClusterFromBlocks(watched, blocks, pairWalk: new() { MaxDegreeOfParallelism = 4, StagePairs = 4, Grain = 1 });
            one = Merge.ClusterFromBlocks(siblings, blocks, pairWalk: OneThread);
        }
        using (MatchSettings.Defaults.Use())
            defaults = Merge.ClusterFromBlocks(siblings, blocks, pairWalk: OneThread);

        Assert.Equal(4, watched.SettingsByThread.Count);
        Assert.All(watched.SettingsByThread.Values, s => Assert.Same(tenant, s));
        AssertSameResult(one, split);
        Assert.Equal(8, one.IdentityCount);
        Assert.Equal(4, defaults.IdentityCount);
    }

    [Fact]
    public void OneThread_ScoresOnTheCallingThread()
    {
        var watched = new WatchedRecords(GoldenReasonTests.Corpus(), threads: 1);
        using (MatchSettings.Defaults.Use())
            Merge.ClusterFromBlocks(watched, OneBlock(watched.Count), pairWalk: OneThread);
        Assert.Equal(Environment.CurrentManagedThreadId, Assert.Single(watched.SettingsByThread).Key);
    }

    /// <summary>Records that cannot be read for two of them: record 2 after a pause, record 4 at once.</summary>
    private sealed class FailingRecords(List<RealRecord> inner) : IReadOnlyList<RealRecord>
    {
        public RealRecord this[int index] => index switch
        {
            2 => Fail(index, pause: true),
            4 => Fail(index, pause: false),
            _ => inner[index],
        };

        private static RealRecord Fail(int index, bool pause)
        {
            if (pause) Thread.Sleep(50);
            throw new InvalidOperationException($"record {index}");
        }

        public int Count => inner.Count;
        public IEnumerator<RealRecord> GetEnumerator() => inner.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Fact]
    public void AScoringFailure_ReachesTheCaller_AsOneThreadMeetsIt()
    {
        // Walk order: (0,1), (0,2), (0,3), (0,4) ... The pair with record 2 fails first in walk order, the pairs with
        // record 4 fail first in time.
        var recs = new FailingRecords(GoldenReasonTests.Corpus());
        var blocks = OneBlock(recs.Count);
        string Failure(PairWalkOptions walk)
        {
            using (MatchSettings.Defaults.Use())
                return Assert.Throws<InvalidOperationException>(() => Merge.ClusterFromBlocks(recs, blocks, pairWalk: walk)).Message;
        }
        Assert.Equal("record 2", Failure(OneThread));
        Assert.Equal("record 2", Failure(new() { MaxDegreeOfParallelism = 4, StagePairs = 21, Grain = 1 }));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void ADegreeBelowOne_IsRefused(int degree)
    {
        var recs = GoldenReasonTests.Corpus();
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            Merge.ClusterFromBlocks(recs, OneBlock(recs.Count), pairWalk: new() { MaxDegreeOfParallelism = degree }));
    }

    [Fact]
    public void TheDefault_IsEveryCore() => Assert.Equal(Environment.ProcessorCount, PairWalkOptions.Default.MaxDegreeOfParallelism);

    [Fact]
    public void AWalkOverAFewRecords_AllocatesForAFewRecords()
    {
        var recs = GoldenReasonTests.Corpus();
        var blocks = OneBlock(recs.Count);
        using var scope = MatchSettings.Defaults.Use();
        Merge.ClusterFromBlocks(recs, blocks, pairWalk: OneThread);
        long before = GC.GetAllocatedBytesForCurrentThread();
        Merge.ClusterFromBlocks(recs, blocks, pairWalk: OneThread);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allocated < 8 << 20, $"{allocated:N0} bytes for {recs.Count} records");
    }

    // ---------------------------------------------------------------- the pair set

    [Fact]
    public void PairSet_AllUnique_EachKeyIsNewOnce()
    {
        var set = new PairSet(1000);
        var keys = Enumerable.Range(0, 1000).Select(i => Key(i / 40, 1000 + i)).ToList();
        Assert.All(keys, k => Assert.True(set.Add(k)));
        Assert.All(keys, k => Assert.False(set.Add(k)));
    }

    [Fact]
    public void PairSet_AllDuplicate_OnlyTheFirstIsNew()
    {
        var set = new PairSet(100);
        Assert.True(set.Add(Key(3, 7)));
        for (int i = 0; i < 99; i++) Assert.False(set.Add(Key(3, 7)));
    }

    [Fact]
    public void PairSet_KeysThatShareASlot_AllStay_PastTheEndOfTheTableToo()
    {
        var set = new PairSet(8);
        Assert.Equal(16, set.Capacity);
        // The set's own hash: the top four bits of the key times the 64-bit golden ratio pick one of 16 slots.
        int Slot(long key) => (int)((ulong)key * 0x9E3779B97F4A7C15UL >> 60);
        var candidates = Enumerable.Range(1, 10_000).Select(i => Key(i, i + 1)).ToList();
        var last = candidates.Where(k => Slot(k) == 15).Take(4).ToList();
        var first = candidates.Where(k => Slot(k) == 0).Take(2).ToList();
        Assert.Equal(4, last.Count);
        Assert.Equal(2, first.Count);

        Assert.All(last, k => Assert.True(set.Add(k)));     // slot 15, then 0, 1 and 2
        Assert.All(first, k => Assert.True(set.Add(k)));    // pushed past that run
        Assert.All(last.Concat(first), k => Assert.False(set.Add(k)));
    }

    [Fact]
    public void PairSet_NearlyFull_StillExact_AndRefusesItsLastFreeSlot()
    {
        var set = new PairSet(8);
        var keys = Enumerable.Range(1, 15).Select(i => Key(i, 100 + i)).ToList();
        Assert.All(keys, k => Assert.True(set.Add(k)));
        Assert.All(keys, k => Assert.False(set.Add(k)));
        Assert.Throws<InvalidOperationException>(() => set.Add(Key(500, 600)));
    }

    [Theory]
    [InlineData(0, 2)]
    [InlineData(1, 2)]
    [InlineData(2, 4)]
    [InlineData(3, 8)]
    [InlineData(21, 64)]
    [InlineData(1024, 2048)]
    [InlineData(1025, 4096)]
    [InlineData(26_249_090, 1 << 26)]
    public void PairSet_IsSizedFromTheSlotCount_APowerOfTwoAtMostHalfFull(long slots, int capacity)
    {
        if (slots > 1 << 20) Assert.Equal(capacity, PowerOfTwoFor(slots));   // too large to allocate here
        else Assert.Equal(capacity, new PairSet(slots).Capacity);

        static int PowerOfTwoFor(long n)
        {
            int bits = 1;
            while ((1L << bits) < 2 * n) bits++;
            return 1 << bits;
        }
    }

    [Fact]
    public void PairSet_PastTheLargestTable_KeysGoToAHashSet()
    {
        var set = new PairSet(100, maxTableKeys: 10);
        Assert.Equal(0, set.Capacity);
        Assert.True(set.Add(Key(1, 2)));
        Assert.False(set.Add(Key(1, 2)));
        Assert.True(set.Add(Key(2, 1_000_000)));
    }
}
