using ShiftSoftware.ADP.Darlastic.Engine;
using ShiftSoftware.ADP.Darlastic.Shared;
using Xunit;

namespace ShiftSoftware.ADP.Darlastic.Engine.Tests;

/// <summary>
/// Steward decisions about people (<see cref="StewardVerdict.SameSet"/>, <see cref="StewardVerdict.SeparateSet"/>), as
/// <see cref="Merge.ClusterFromBlocks"/> applies them, and values set on a person (<see cref="StewardOverrides.AddForPerson"/>).
/// The fixtures run through the real scorer, and each test first checks the band its fixture is in.
/// </summary>
public class StewardSetDecisionTests
{
    private const double AutoMergeThreshold = 0.90;

    private static RealRecord Rec(int idx, string src, string id, string name, string? phone = null) =>
        new(idx, src, id, name, name, phone is null ? [] : [phone], [], null, null);

    /// <summary>Two siblings who share a phone (a band pair), and three slices of one name chain who share another
    /// phone (auto-merge pairs).</summary>
    private static List<RealRecord> Corpus() =>
    [
        Rec(0, "dms", "sib-a",   "ahmed jafar salim", "7701234567"),
        Rec(1, "crm", "sib-b",   "omar jafar salim",  "7701234567"),
        Rec(2, "dms", "chain-c", "ahmed ali",         "7709998888"),
        Rec(3, "crm", "chain-d", "ahmed ali hassan",  "7709998888"),
        Rec(4, "app", "chain-e", "ahmed ali hassan",  "7709998888"),
    ];

    private static (string, string) Key(RealRecord r) => (r.SourceSystem, r.SourceRecordId);

    private static Merge.Result Cluster(List<RealRecord> recs, StewardConstraints? c = null) =>
        Merge.ClusterFromBlocks(recs, new RealMatcher.BlockingResult { Blocks = [[.. Enumerable.Range(0, recs.Count)]] },
            AutoMergeThreshold, c);

    private static bool SameIdentity(Merge.Result r, int a, int b)
    {
        int Find(int x) { var p = r.Parent; while (p[x] != x) x = p[x]; return x; }
        return Find(a) == Find(b);
    }

    private static bool Queued(Merge.Result r, int a, int b) =>
        r.StewardPairs.Any(p => (p.A == a && p.B == b) || (p.A == b && p.B == a));

    private static StewardConstraints Decisions(params (long Id, string Kind, int[][] Persons)[] decisions)
    {
        var recs = Corpus();
        var c = new StewardConstraints();
        foreach (var (id, kind, persons) in decisions)
            c.AddSet(id, id, kind, [.. persons.Select(p => (IReadOnlyList<(string, string)>)[.. p.Select(i => Key(recs[i]))])]);
        return c;
    }

    [Fact]
    public void Fixtures_AreInTheBandsTheTestsAssume()
    {
        var recs = Corpus();
        Assert.InRange(RealMatcher.Score(recs[0], recs[1]), Merge.StewardThreshold, AutoMergeThreshold);
        Assert.True(RealMatcher.Score(recs[2], recs[3]) >= AutoMergeThreshold);
        Assert.True(RealMatcher.Score(recs[3], recs[4]) >= AutoMergeThreshold);
        Assert.True(RealMatcher.Score(recs[2], recs[4]) >= AutoMergeThreshold);

        var r = Cluster(recs);
        Assert.True(Queued(r, 0, 1));
        Assert.True(SameIdentity(r, 2, 4));
    }

    [Fact]
    public void SameSet_JoinsThePersonsRecords_AndTheirPairLeavesTheQueue()
    {
        var r = Cluster(Corpus(), Decisions((1, StewardVerdict.SameSet, [[0, 1]])));

        Assert.True(SameIdentity(r, 0, 1));
        Assert.False(Queued(r, 0, 1));
        Assert.Equal(1, r.StewardSetsApplied);
        Assert.Equal(0, r.StewardSetConflicts);
    }

    [Fact]
    public void SeparateSet_KeepsThePeopleApart_AndTheirPairLeavesTheQueue()
    {
        var r = Cluster(Corpus(), Decisions((1, StewardVerdict.SeparateSet, [[0], [1]])));

        Assert.False(SameIdentity(r, 0, 1));
        Assert.False(Queued(r, 0, 1));
        Assert.Equal(1, r.StewardHeldApartPairs);
        Assert.Equal(1, r.StewardSetsApplied);
    }

    [Fact]
    public void SeparateSet_HoldsThroughARecordTheDecisionDoesNotName()
    {
        // chain-c and chain-e are different people; chain-d, which the steward did not name, auto-merges with both.
        var r = Cluster(Corpus(), Decisions((1, StewardVerdict.SeparateSet, [[2], [4]])));

        Assert.False(SameIdentity(r, 2, 4));
        Assert.True(SameIdentity(r, 3, 2) ^ SameIdentity(r, 3, 4), "the unnamed record joins exactly one side");
        Assert.True(r.ConflictBlockedEdges > 0);
    }

    [Fact]
    public void NewerSame_ThatContradictsAnOlderSeparate_IsNotApplied()
    {
        var r = Cluster(Corpus(), Decisions(
            (1, StewardVerdict.SeparateSet, [[0], [1]]),
            (2, StewardVerdict.SameSet, [[0, 1]])));

        Assert.False(SameIdentity(r, 0, 1));
        Assert.Equal(1, r.StewardSetsApplied);
        Assert.Equal(1, r.StewardSetConflicts);
    }

    [Fact]
    public void NewerSeparate_ThatContradictsAnOlderSame_IsNotApplied()
    {
        var r = Cluster(Corpus(), Decisions(
            (1, StewardVerdict.SameSet, [[0, 1]]),
            (2, StewardVerdict.SeparateSet, [[0], [1]])));

        Assert.True(SameIdentity(r, 0, 1));
        Assert.Equal(1, r.StewardSetsApplied);
        Assert.Equal(1, r.StewardSetConflicts);
    }

    [Fact]
    public void ASame_ThatAPairVerdictDifferentContradicts_IsNotApplied_AndItsBatchIsNamed()
    {
        var recs = Corpus();
        var c = Decisions((7, StewardVerdict.SameSet, [[0, 1]]));
        c.Add(StewardVerdict.Separate, Merge.PairKey(recs[0], recs[1]));

        var r = Cluster(recs, c);

        Assert.False(SameIdentity(r, 0, 1));
        Assert.Equal(1, r.StewardSetConflicts);
        Assert.Contains(7L, r.StewardBatchesInConflict);
        Assert.Contains(7L, r.StewardBatchesNotApplied);
    }

    [Fact]
    public void ADecisionWhoseRecordsAreGone_AppliesToNothing_AndIsCounted()
    {
        var c = new StewardConstraints();
        c.AddSet(1, 1, StewardVerdict.SeparateSet, [[("dms", "gone-1")], [("crm", "gone-2")]]);
        var before = Cluster(Corpus());
        var after = Cluster(Corpus(), c);

        Assert.Equal(1, after.StewardSetUnmatched);
        Assert.Equal(0, after.StewardSetsApplied);
        Assert.Equal(before.IdentityCount, after.IdentityCount);
        Assert.Equal(before.StewardPairs.Count, after.StewardPairs.Count);
    }

    [Fact]
    public void PersonValues_GoToTheCustomerHoldingMostOfThePersonsRecords()
    {
        var o = new StewardOverrides();
        o.AddForPerson([("dms", "1"), ("dms", "2"), ("dms", "3")], GoldenAttribute.FullName, "kept name", DateTime.UtcNow, 7);
        var rootOf = new Dictionary<(string, string), int> { [("dms", "1")] = 10, [("dms", "2")] = 20, [("dms", "3")] = 20 };
        o.Place((s, id) => rootOf.TryGetValue((s, id), out var r) ? r : null);

        Assert.Equal([(GoldenAttribute.FullName, "kept name")], o.For([], 20));
        Assert.Empty(o.For([], 10));
    }

    [Fact]
    public void PersonValues_OnATie_GoToTheCustomerHoldingTheLowestRecordKey()
    {
        var o = new StewardOverrides();
        o.AddForPerson([("dms", "b"), ("dms", "a")], GoldenAttribute.Phone, "7700000000", DateTime.UtcNow, 7);
        var rootOf = new Dictionary<(string, string), int> { [("dms", "a")] = 20, [("dms", "b")] = 10 };
        o.Place((s, id) => rootOf.TryGetValue((s, id), out var r) ? r : null);

        Assert.Single(o.For([], 20));
        Assert.Empty(o.For([], 10));
    }

    [Fact]
    public void PersonValues_AndRecordValues_TheNewestWins()
    {
        var o = new StewardOverrides();
        var member = Rec(0, "dms", "a", "x");
        o.Add("dms", "a", GoldenAttribute.FullName, "older", new DateTime(2026, 1, 1), 1);
        o.AddForPerson([("dms", "a")], GoldenAttribute.FullName, "newer", new DateTime(2026, 2, 1), 2);
        o.Place((s, id) => 5);

        Assert.Equal([(GoldenAttribute.FullName, "newer")], o.For([member], 5));
    }
}
