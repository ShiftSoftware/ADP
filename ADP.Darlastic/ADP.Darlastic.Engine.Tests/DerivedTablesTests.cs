using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;
using Xunit;

namespace ShiftSoftware.ADP.Darlastic.Engine.Tests;

/// <summary>
/// The derived tables (staged records, queue, edges, catalogue, counts, summaries) are kept equal to each run by
/// writing only the rows that differ: the comparison that decides it, and the numbers staged records carry.
/// Values are synthetic.
/// </summary>
public class DerivedTablesTests
{
    private static int[] Numbers(bool[] staged, int[] stored, params int[] retired) => Registry.StagedNumbers(staged, stored, retired);

    private static bool[] All(int n) => [.. Enumerable.Repeat(true, n)];

    private static int[] None(int n) => [.. Enumerable.Repeat(-1, n)];

    [Fact]
    public void AColdTable_NumbersEveryStagedRecordByItsIndex()
    {
        Assert.Equal([0, 1, 2, 3], Numbers(All(4), None(4)));
        Assert.Equal([-1, 1, -1, 3], Numbers([false, true, false, true], None(4)));
    }

    [Fact]
    public void ARecordKeepsItsStoredNumber_SoMovingInTheFeedOrderChangesNothing()
    {
        // Record 0 went: the others moved up one place and keep the numbers they were staged with.
        Assert.Equal([1, 2, 3], Numbers(All(3), [1, 2, 3], retired: 0));
    }

    [Fact]
    public void ANewRecordTakesItsIndex_WhenNoStoredRowCarriesIt_ElseAFreshNumber()
    {
        // Appended at the end: its index is free.
        Assert.Equal([0, 1, 2], Numbers(All(3), [0, 1, -1]));
        // Inserted at the front: index 0 is carried by a stored row, so it takes the next number above every one.
        Assert.Equal([3, 0, 1, 2], Numbers(All(4), [-1, 0, 1, 2]));
        // A removed row's number is not given out again in the same run.
        Assert.Equal([0, 2, 3], Numbers(All(3), [0, -1, -1], retired: 1));
    }

    [Fact]
    public void NumbersAreUnique_WhateverIsKeptAddedAndRemoved()
    {
        var random = new Random(20261130);
        for (int round = 0; round < 200; round++)
        {
            int n = random.Next(1, 60);
            var staged = Enumerable.Range(0, n).Select(_ => random.Next(4) > 0).ToArray();
            // Stored numbers: a shuffled set of distinct numbers on some records, the rest of them retired.
            var pool = Enumerable.Range(0, n + 20).OrderBy(_ => random.Next()).ToList();
            var stored = None(n);
            var retired = new List<int>();
            for (int i = 0; i < n; i++)
                if (random.Next(3) > 0) stored[i] = Take(pool);
            for (int i = 0; i < 5; i++) retired.Add(Take(pool));

            var numbers = Registry.StagedNumbers(staged, stored, retired);

            var given = numbers.Where(x => x >= 0).ToList();
            Assert.Equal(given.Count, given.Distinct().Count());
            Assert.Empty(given.Intersect(retired));
            for (int i = 0; i < n; i++)
            {
                if (!staged[i]) Assert.Equal(-1, numbers[i]);
                else if (stored[i] >= 0) Assert.Equal(stored[i], numbers[i]);
            }
        }

        static int Take(List<int> pool) { int x = pool[^1]; pool.RemoveAt(pool.Count - 1); return x; }
    }

    [Fact]
    public void AStoredPayloadsNumber_IsReadFromItsStart()
    {
        var record = new RealRecord(5, "src-a", "1", "kestrel morrow", "kestrel morrow", ["7700000101"], [], null, null);
        string payload = Registry.StagedPayload(record, 1_456_150);
        Assert.StartsWith("{\"Idx\":1456150,", payload);
        Assert.Equal(1_456_150, Registry.StoredNumber(payload[..24]));
        Assert.Equal(7, Registry.StoredNumber("{\"Idx\":7}"));
        Assert.Equal(-1, Registry.StoredNumber("{\"SourceSystem\":\"src-a\""));
        Assert.Equal(-1, Registry.StoredNumber("{\"Idx\":-3,"));
        Assert.Equal(-1, Registry.StoredNumber(null));
    }

    [Fact]
    public void ThePayloadHash_IsWhatSqlServerGivesForTheNvarcharText()
    {
        // HASHBYTES('SHA2_256', N'{"Idx":7,"SourceSystem":"src-a"}') on SQL Server: the SHA-256 of the UTF-16 bytes.
        const string Text = "{\"Idx\":7,\"SourceSystem\":\"src-a\"}";
        var fromServer = Convert.FromHexString("FA05FC36BC3122DC5D1D5FA9CBD172DDB64FF80311C262DA554A8E0B49A04FDB");
        Assert.Equal(Registry.Sha256Value.From(fromServer), Registry.Sha256Value.Of(Text));
        Assert.Equal(Registry.Sha256Value.From(SHA256.HashData(Encoding.Unicode.GetBytes(Text))), Registry.Sha256Value.Of(Text));
        Assert.NotEqual(Registry.Sha256Value.Of(Text + " "), Registry.Sha256Value.Of(Text));
    }

    private sealed record Row(string Key, int Value);

    private static Registry.TablePlan<Row, Row> Compare(Row[] rows, Row[] stored, Row[]? alsoRemoved = null, bool rewrite = false) =>
        Registry.Compare(rows, r => r.Key, stored.ToDictionary(r => r.Key), (was, r) => was.Value == r.Value, alsoRemoved, rewrite);

    [Fact]
    public void TheComparison_SortsRowsIntoAddedChangedUnchangedAndRemoved()
    {
        var plan = Compare(
            rows: [new("a", 1), new("b", 2), new("c", 3), new("d", 4), new("e", 5), new("new", 6)],
            stored: [new("a", 1), new("b", 2), new("c", 3), new("d", 4), new("e", 9), new("gone", 7)],
            alsoRemoved: [new("unmatchable", 8)]);

        Assert.False(plan.Rewrite);
        Assert.Equal(["new"], plan.Added.Select(r => r.Key));
        Assert.Equal([("e", 9, 5)], plan.Changed.Select(c => (c.Row.Key, c.Stored.Value, c.Row.Value)));
        Assert.Equal(["gone", "unmatchable"], plan.Removed.Select(r => r.Key));
        Assert.Equal(4, plan.Unchanged);
        Assert.Equal(new Registry.DerivedTableWrites(2, 2, 4), plan.Writes);
    }

    [Fact]
    public void NothingChanged_WritesNothing()
    {
        var plan = Compare([new("a", 1), new("b", 2)], [new("a", 1), new("b", 2)]);
        Assert.Equal(new Registry.DerivedTableWrites(0, 0, 2), plan.Writes);
        Assert.False(plan.Writes.Changed);
    }

    [Fact]
    public void PastHalfTheStoredRowsChangedOrRemoved_TheTableIsRewrittenWhole()
    {
        var plan = Compare([new("a", 10), new("b", 20), new("c", 3)], [new("a", 1), new("b", 2), new("c", 3)]);
        Assert.True(plan.Rewrite);
        Assert.Equal(["a", "b", "c"], plan.Added.Select(r => r.Key));
        Assert.Empty(plan.Changed);
        Assert.Empty(plan.Removed);
        Assert.Equal(new Registry.DerivedTableWrites(3, 3, 0, Rewritten: true), plan.Writes);

        // An empty table only gains rows: no rewrite to speak of.
        var cold = Compare([new("a", 1)], []);
        Assert.False(cold.Rewrite);
        Assert.Equal(new Registry.DerivedTableWrites(1, 0, 0), cold.Writes);
    }

    [Fact]
    public void AskedToRewrite_EveryRowIsWrittenAndEveryStoredRowRemoved()
    {
        var plan = Compare([new("a", 1)], [new("a", 1), new("b", 2)], alsoRemoved: [new("x", 3)], rewrite: true);
        Assert.True(plan.Rewrite);
        Assert.Equal(new Registry.DerivedTableWrites(1, 3, 0, Rewritten: true), plan.Writes);
    }
}

/// <summary>
/// The derived tables against a real SQL Server — opt-in, like <see cref="RegistryResolveLockTests"/>: set
/// <c>DARLASTIC_TEST_SQL</c> to a scratch database nobody else uses (the test empties its registry tables). A run that
/// changes nothing writes no derived row; a run that removes a record early in the order and changes another writes
/// only their rows, and leaves the tables exactly as a full rewrite would, but for the run stamps and edge numbers.
/// </summary>
[Collection(nameof(RegistryEnvironmentCollection))]
public sealed class DerivedTablesSqlTests
{
    private const string Variable = "DARLASTIC_TEST_SQL";
    private const string Tenant = "synthetic-a";
    private static readonly string[] EngineVariables = ["DARLASTIC_SQL", "DARLASTIC_DB", "DARLASTIC_SCHEMA_MANAGED", "DARLASTIC_TENANT", "DARLASTIC_FORCE"];
    private static readonly string[] Tables = ["StewardRecord", "StewardQueue", "IdentityEdge", "CaseCatalog", "CaseCategoryCount", "IdentitySummary"];

    private static string Sql()
    {
        var configured = Environment.GetEnvironmentVariable(Variable);
        Assert.SkipWhen(string.IsNullOrWhiteSpace(configured), $"{Variable} is not set (opt-in SQL Server test).");
        return new SqlConnectionStringBuilder(configured) { Pooling = false }.ConnectionString;
    }

    private static RealRecord Rec(string src, string id, string name, string phone) => new(0, src, id, name, name, [phone], [], null, null);

    /// <summary>A name written short and long on one phone (merged), two relatives on a household phone (queued),
    /// a loner, a company line beside a person, and two records of one more person.</summary>
    private static List<RealRecord> Corpus() =>
    [
        Rec("src-a", "slice-1", "kestrel morrow", "7700000101"),
        Rec("src-b", "slice-2", "kestrel morrow tanager", "7700000101"),
        Rec("src-a", "home-1", "marek varden quill tanager", "7700000202"),
        Rec("src-b", "home-2", "tobias varden quill tanager", "7700000202"),
        Rec("src-c", "alone", "pellam rook", "7700000303"),
        Rec("src-a", "org-1", "sample parts stock", "7700000404") with { IsOrgPlaceholder = true },
        Rec("src-b", "org-2", "brindle hawk", "7700000404"),
        Rec("src-c", "extra-1", "orrin vale", "7700000505"),
        Rec("src-d", "extra-2", "orrin vale", "7700000505"),
    ];

    private static Registry.RunMetrics Resolve(List<RealRecord> records)
    {
        var recs = records.Select((r, i) => r with { Idx = i }).ToList();
        var merge = Merge.ClusterFromBlocks(recs, RealMatcher.BuildBlocks(recs), 0.90, perGoldenEvidence: true);
        return Registry.RunResolve(recs, merge);
    }

    private static void Run(string sql, Action body)
    {
        var saved = EngineVariables.ToDictionary(v => v, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var v in EngineVariables) Environment.SetEnvironmentVariable(v, null);
            Environment.SetEnvironmentVariable("DARLASTIC_SQL", sql);
            Environment.SetEnvironmentVariable("DARLASTIC_TENANT", Tenant);
            // Removing one record of nine is past the engine's mass-change guard.
            Environment.SetEnvironmentVariable("DARLASTIC_FORCE", "1");
            body();
        }
        finally
        {
            foreach (var (v, value) in saved) Environment.SetEnvironmentVariable(v, value);
            Registry.RewriteDerivedTables = false;
            Clear(sql);   // the other opt-in tests resolve nothing against this registry
        }
    }

    /// <summary>Empties the registry tables of the scratch database (the engine bootstraps them on the next run).</summary>
    private static void Clear(string sql)
    {
        using var conn = new SqlConnection(sql);
        conn.Open();
        foreach (var t in new[] { "StewardRecord", "StewardQueue", "IdentityEdge", "CaseCatalog", "CaseCategoryCount", "IdentitySummary",
                                  "ProjectionState", "SourceProfile", "IdentityRedirect", "Identity", "ResolveRun", "StewardDecision" })
        {
            using var cmd = new SqlCommand($"IF OBJECT_ID('Darlastic.[{t}]') IS NOT NULL DELETE FROM Darlastic.[{t}]", conn);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Every derived row as text, sorted per table; <paramref name="stamps"/> includes RunID and EdgeID.</summary>
    private static Dictionary<string, List<string>> Snapshot(string sql, bool stamps)
    {
        var result = new Dictionary<string, List<string>>();
        using var conn = new SqlConnection(sql);
        conn.Open();
        foreach (var t in Tables)
        {
            var rows = new List<string>();
            using var cmd = new SqlCommand($"SELECT * FROM Darlastic.[{t}]", conn);
            using var r = cmd.ExecuteReader();
            while (r.Read())
                rows.Add(string.Join("|", Enumerable.Range(0, r.FieldCount)
                    .Where(i => stamps || r.GetName(i) is not ("RunID" or "EdgeID"))
                    .Select(i => r.IsDBNull(i) ? "<null>" : Convert.ToString(r.GetValue(i), System.Globalization.CultureInfo.InvariantCulture))));
            rows.Sort(StringComparer.Ordinal);
            result[t] = rows;
        }
        return result;
    }

    private static void AssertSame(Dictionary<string, List<string>> expected, Dictionary<string, List<string>> actual)
    {
        foreach (var t in Tables) Assert.Equal(expected[t], actual[t]);
    }

    [Fact]
    public void ARunThatChangesNothing_WritesNoDerivedRow()
    {
        var sql = Sql();
        Run(sql, () =>
        {
            Clear(sql);
            var cold = Resolve(Corpus());
            Assert.All(cold.DerivedTables, kv => Assert.Equal(0, kv.Value.Removed));
            Assert.Equal(Corpus().Count, cold.DerivedTables[Registry.DerivedTable.StewardRecord].Written);
            var before = Snapshot(sql, stamps: true);

            var again = Resolve(Corpus());

            Assert.True(again.IsZeroDelta);
            Assert.All(again.DerivedTables, kv => Assert.False(kv.Value.Changed, kv.Key));
            AssertSame(before, Snapshot(sql, stamps: true));
        });
    }

    [Fact]
    public void ASmallChange_WritesOnlyItsRows_AndLeavesWhatAFullRewriteLeaves()
    {
        var sql = Sql();
        // Record 0 goes (every later record moves up one place) and record 7 changes its phone.
        var changed = Corpus().Skip(1).Select(r => r.SourceRecordId == "extra-1" ? r with { Phones = ["7700000606"] } : r).ToList();

        Dictionary<string, List<string>> written = [], rewritten = [];
        Registry.RunMetrics small = null!;
        Run(sql, () =>
        {
            Clear(sql);
            Resolve(Corpus());
            small = Resolve(changed);
            written = Snapshot(sql, stamps: false);

            Clear(sql);
            Resolve(Corpus());
            Registry.RewriteDerivedTables = true;
            Resolve(changed);
            rewritten = Snapshot(sql, stamps: false);
        });

        // The staged records: the record that went is removed, the changed one written, and the seven that only moved
        // keep their rows (their payload carries the number they were staged with).
        Assert.Equal(new Registry.DerivedTableWrites(1, 1, 7), small.DerivedTables[Registry.DerivedTable.StewardRecord]);
        AssertSame(rewritten, written);
        var numbers = written["StewardRecord"].Select(row => Registry.StoredNumber(row.Split('|')[2][..24])).ToList();
        Assert.Equal(numbers.Count, numbers.Distinct().Count());
        Assert.DoesNotContain(0, numbers);
    }
}
