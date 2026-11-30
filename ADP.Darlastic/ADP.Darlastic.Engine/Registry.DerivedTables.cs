using System.Buffers.Binary;
using System.Data;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace ShiftSoftware.ADP.Darlastic.Engine;

/// <summary>
/// The derived tables a resolve keeps for browsing surfaces: the staged records, the steward queue, the auto-merge
/// edges, the case catalogue and its counts, and the identity summaries. They hold what only the resolve's pair walk
/// and survivorship know (corpus-wide counts, how each identity was assembled, the records behind each case), so a
/// surface can serve them without the sources or a re-score of the corpus. Each is a function of the run, and each is
/// kept equal to it by writing only the rows that differ: before the write transaction every stored row is compared
/// with the row this run would write (the staged records by a SHA-256 of their payload, taken by SQL Server), and
/// inside it only added and changed rows are written and only rows that went are deleted. A run that changes
/// nothing writes nothing to these tables. A row's <c>RunID</c> is the run that last wrote it. None of this is part
/// of the zero-delta acceptance, which stays on the projection hashes.
///
/// <para>A table that would change in more than half of its stored rows (or that holds what a keyed comparison
/// cannot sort out, such as two stored edges for one pair) is rewritten whole instead, as every run used to.</para>
/// </summary>
public static partial class Registry
{
    /// <summary>What one run did to one derived table: rows written (added or changed), rows removed, and rows left
    /// as they were. <paramref name="Rewritten"/>: the table was emptied and written whole.</summary>
    public sealed record DerivedTableWrites(int Written, int Removed, int Unchanged, bool Rewritten = false)
    {
        public bool Changed => Written > 0 || Removed > 0;
    }

    /// <summary>The derived tables, by the names <see cref="RunMetrics.DerivedTables"/> uses.</summary>
    public static class DerivedTable
    {
        public const string StewardRecord = "StewardRecord";
        public const string StewardQueue = "StewardQueue";
        public const string IdentityEdge = "IdentityEdge";
        public const string CaseCatalog = "CaseCatalog";
        public const string CaseCategoryCount = "CaseCategoryCount";
        public const string IdentitySummary = "IdentitySummary";
    }

    // ------------------------------------------------------------------ plan: this run's rows against the stored ones

    /// <summary>One table's rows against its stored rows, sorted by key.</summary>
    internal sealed class TablePlan<TRow, TStored>
    {
        /// <summary>Empty the table and write <see cref="Added"/> (every row of this run).</summary>
        public bool Rewrite;
        public List<TRow> Added = [];
        public List<(TStored Stored, TRow Row)> Changed = [];
        public List<TStored> Removed = [];
        public int Unchanged;
        public int StoredRows;

        public DerivedTableWrites Writes => Rewrite
            ? new DerivedTableWrites(Added.Count, StoredRows, 0, Rewritten: true)
            : new DerivedTableWrites(Added.Count + Changed.Count, Removed.Count, Unchanged);
    }

    /// <summary>
    /// Sorts <paramref name="rows"/> against <paramref name="stored"/> by key: added, changed (<paramref name="same"/>
    /// false), unchanged; stored rows no row claims are removed, as are <paramref name="alsoRemoved"/> (stored rows
    /// that cannot match any). <paramref name="rewrite"/>, or more than half of the stored rows changed or removed,
    /// plans a rewrite of the whole table instead. <paramref name="stored"/> is consumed.
    /// </summary>
    internal static TablePlan<TRow, TStored> Compare<TKey, TRow, TStored>(IReadOnlyList<TRow> rows, Func<TRow, TKey> keyOf,
        Dictionary<TKey, TStored> stored, Func<TStored, TRow, bool> same, IReadOnlyList<TStored>? alsoRemoved = null, bool rewrite = false)
        where TKey : notnull
    {
        var plan = new TablePlan<TRow, TStored> { StoredRows = stored.Count + (alsoRemoved?.Count ?? 0) };
        rewrite |= RewriteDerivedTables;
        if (!rewrite)
        {
            foreach (var row in rows)
            {
                if (!stored.Remove(keyOf(row), out var was)) plan.Added.Add(row);
                else if (same(was, row)) plan.Unchanged++;
                else plan.Changed.Add((was, row));
            }
            plan.Removed.AddRange(stored.Values);
            if (alsoRemoved is not null) plan.Removed.AddRange(alsoRemoved);
            rewrite = plan.StoredRows > 0 && (long)(plan.Changed.Count + plan.Removed.Count) * 2 > plan.StoredRows;
        }
        if (rewrite)
        {
            plan.Rewrite = true;
            plan.Added = [.. rows];
            plan.Changed.Clear();
            plan.Removed.Clear();
            plan.Unchanged = 0;
        }
        return plan;
    }

    /// <summary>
    /// The number each staged record carries in its payload (<see cref="RealRecord.Idx"/>, the record's key in a
    /// browsing surface): a record keeps the number its stored row carries, so a record that moved in the feed order
    /// is not rewritten for that alone; a newly staged record takes its index in this run when no stored row carries
    /// that number, else the next number above every number in use. Numbers are never shared, and the numbers of
    /// rows this run removes (<paramref name="retired"/>) are not given out again in the same run.
    /// </summary>
    /// <param name="staged">Per record index: staged this run.</param>
    /// <param name="storedNumber">Per record index: the number its stored row carries, or -1.</param>
    /// <returns>Per record index: its number, or -1 when it is not staged.</returns>
    internal static int[] StagedNumbers(IReadOnlyList<bool> staged, IReadOnlyList<int> storedNumber, IEnumerable<int> retired)
    {
        int n = staged.Count;
        var numbers = new int[n];
        var used = new HashSet<int>(retired);
        for (int i = 0; i < n; i++)
            if (staged[i] && storedNumber[i] >= 0) used.Add(storedNumber[i]);
        int next = used.Count == 0 ? 0 : used.Max() + 1;
        for (int i = 0; i < n; i++)
        {
            if (!staged[i]) { numbers[i] = -1; continue; }
            if (storedNumber[i] >= 0) { numbers[i] = storedNumber[i]; continue; }
            if (used.Add(i))
            {
                numbers[i] = i;
                if (i >= next) next = i + 1;
                continue;
            }
            while (!used.Add(next)) next++;
            numbers[i] = next++;
        }
        return numbers;
    }

    /// <summary>The number at the start of a stored payload (<c>{"Idx":123,...</c>, as the engine serializes a
    /// record), or -1 when the prefix holds none.</summary>
    internal static int StoredNumber(string? prefix)
    {
        const string Head = "{\"Idx\":";
        if (prefix is null || !prefix.StartsWith(Head, StringComparison.Ordinal)) return -1;
        int end = prefix.IndexOf(',', Head.Length);
        if (end < 0) end = prefix.IndexOf('}', Head.Length);
        return end > Head.Length && int.TryParse(prefix.AsSpan(Head.Length, end - Head.Length), NumberStyles.None,
            CultureInfo.InvariantCulture, out int number) ? number : -1;
    }

    /// <summary>A SHA-256 as four words: what SQL Server's <c>HASHBYTES('SHA2_256', Payload)</c> gives for an
    /// <c>nvarchar</c> payload, and what <see cref="Of"/> gives for the same text (its UTF-16 bytes).</summary>
    internal readonly record struct Sha256Value(ulong A, ulong B, ulong C, ulong D)
    {
        public static Sha256Value Of(string text)
        {
            Span<byte> h = stackalloc byte[32];
            SHA256.HashData(MemoryMarshal.AsBytes(text.AsSpan()), h);
            return From(h);
        }

        public static Sha256Value From(ReadOnlySpan<byte> h) => new(
            BinaryPrimitives.ReadUInt64BigEndian(h), BinaryPrimitives.ReadUInt64BigEndian(h[8..]),
            BinaryPrimitives.ReadUInt64BigEndian(h[16..]), BinaryPrimitives.ReadUInt64BigEndian(h[24..]));
    }

    internal sealed class StagedRecordRow(int index, int number)
    {
        public int Index { get; } = index;
        public int Number { get; } = number;
        /// <summary>Filled when the comparison serialized it; written rows without it are serialized when written.</summary>
        public string? Payload { get; set; }
    }

    internal readonly record struct StoredRecordRow(string SourceSystem, string SourceRecordId, Sha256Value Hash);

    internal sealed record QueueRow(string PairKey, float Score, string SourceSystemA, string SourceRecordIdA, string SourceSystemB, string SourceRecordIdB);

    internal sealed record CatalogRow(string PairKey, float Score, long Categories, long Flags,
        string SourceSystemA, string SourceRecordIdA, string SourceSystemB, string SourceRecordIdB);

    internal sealed record CategoryCountRow(string Category, long Total, int Sampled);

    internal sealed record EdgeRow(long Pair, long IdentityId, string SourceSystemA, string SourceRecordIdA,
        string SourceSystemB, string SourceRecordIdB, float Score, long Flags);

    internal readonly record struct StoredEdge(long EdgeId, long IdentityId, float Score, long Flags);

    internal sealed record SummaryRow(long IdentityId, int Members, int Sources, string? Name, long Categories);

    /// <summary>Equal as stored: a REAL score bit for bit, text ordinally.</summary>
    private static bool Same(float a, float b) => BitConverter.SingleToInt32Bits(a) == BitConverter.SingleToInt32Bits(b);

    /// <summary>A record pair as one value, independent of the order the two indices come in.</summary>
    private static long PairOf(int a, int b) => a < b ? ((long)a << 32) | (uint)b : ((long)b << 32) | (uint)a;

    /// <summary>Tests only: rewrite every derived table whole, as every run used to, to compare with.</summary>
    internal static bool RewriteDerivedTables;

    private sealed class DerivedPlan
    {
        public required IReadOnlyList<RealRecord> Records;
        public required TablePlan<StagedRecordRow, StoredRecordRow> StewardRecord;
        public required TablePlan<QueueRow, QueueRow> StewardQueue;
        public required TablePlan<EdgeRow, StoredEdge> IdentityEdge;
        public required TablePlan<CatalogRow, CatalogRow> CaseCatalog;
        public required TablePlan<CategoryCountRow, CategoryCountRow> CaseCategoryCount;
        public required TablePlan<SummaryRow, SummaryRow> IdentitySummary;

        public Dictionary<string, DerivedTableWrites> Writes() => new(StringComparer.Ordinal)
        {
            [DerivedTable.StewardRecord] = StewardRecord.Writes,
            [DerivedTable.StewardQueue] = StewardQueue.Writes,
            [DerivedTable.IdentityEdge] = IdentityEdge.Writes,
            [DerivedTable.CaseCatalog] = CaseCatalog.Writes,
            [DerivedTable.CaseCategoryCount] = CaseCategoryCount.Writes,
            [DerivedTable.IdentitySummary] = IdentitySummary.Writes,
        };
    }

    /// <summary>
    /// This run's rows of every derived table against the stored ones. Reads every stored row (the staged records as
    /// a hash of the payload and the number at its start), so it runs before the write transaction; resolves are
    /// serialized by the applock and nothing else writes these tables.
    /// </summary>
    private static DerivedPlan PlanDerivedTables(SqlConnection conn, IReadOnlyList<RealRecord> records, Merge.Result merge,
        Func<int, long> identityOfRoot, Func<int, int> rootOf,
        List<(long Id, int Members, int Sources, string Name, long Cats)> summaries, bool allRecords)
    {
        var indexOf = new Dictionary<(string, string), int>(records.Count);
        for (int i = 0; i < records.Count; i++) indexOf[(records[i].SourceSystem, records[i].SourceRecordId)] = i;

        return new DerivedPlan
        {
            Records = records,
            StewardRecord = PlanStewardRecords(conn, records, merge, indexOf, allRecords),
            StewardQueue = PlanQueue(conn, records, merge),
            IdentityEdge = PlanEdges(conn, records, merge, indexOf, identityOfRoot, rootOf),
            CaseCatalog = PlanCatalog(conn, records, merge),
            CaseCategoryCount = PlanCategoryCounts(conn, merge),
            IdentitySummary = PlanSummaries(conn, summaries),
        };
    }

    /// <summary>
    /// The staged records — the normalized record behind a queued or catalogued pair, or every record when the run
    /// collected per-golden evidence — as JSON. A record's payload carries the number a browsing surface knows it by
    /// (<see cref="StagedNumbers"/>); it is compared with the stored payload by SHA-256.
    /// </summary>
    private static TablePlan<StagedRecordRow, StoredRecordRow> PlanStewardRecords(SqlConnection conn, IReadOnlyList<RealRecord> records,
        Merge.Result merge, Dictionary<(string, string), int> indexOf, bool allRecords)
    {
        int n = records.Count;
        var staged = new bool[n];
        if (allRecords) Array.Fill(staged, true);
        foreach (var p in merge.StewardPairs) { staged[p.A] = true; staged[p.B] = true; }
        foreach (var c in merge.Catalog) { staged[c.A] = true; staged[c.B] = true; }

        var storedNumber = new int[n];
        Array.Fill(storedNumber, -1);
        var storedHash = new Sha256Value[n];
        var hasStored = new bool[n];
        var gone = new List<StoredRecordRow>();
        var retired = new List<int>();
        using (var cmd = new SqlCommand(
            "SELECT SourceSystem, SourceRecordId, LEFT(Payload, 24), HASHBYTES('SHA2_256', Payload) FROM Darlastic.StewardRecord", conn)
            { CommandTimeout = 600 })
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
            {
                string src = r.GetString(0), id = r.GetString(1);
                int number = StoredNumber(r.IsDBNull(2) ? null : r.GetString(2));
                var hash = r.IsDBNull(3) ? default : ReadHash(r, 3);
                if (indexOf.TryGetValue((src, id), out int i) && staged[i])
                {
                    hasStored[i] = true;
                    storedNumber[i] = number;
                    storedHash[i] = hash;
                }
                else
                {
                    gone.Add(new StoredRecordRow(src, id, hash));
                    if (number >= 0) retired.Add(number);
                }
            }
        }

        var numbers = StagedNumbers(staged, storedNumber, retired);
        var rows = new List<StagedRecordRow>();
        var stored = new Dictionary<int, StoredRecordRow>();
        for (int i = 0; i < n; i++)
        {
            if (!staged[i]) continue;
            rows.Add(new StagedRecordRow(i, numbers[i]));
            if (hasStored[i]) stored[i] = new StoredRecordRow(records[i].SourceSystem, records[i].SourceRecordId, storedHash[i]);
        }

        return Compare(rows, row => row.Index, stored, (was, row) =>
        {
            var payload = StagedPayload(records[row.Index], row.Number);
            if (Sha256Value.Of(payload) == was.Hash) return true;
            row.Payload = payload;
            return false;
        }, gone);
    }

    private static Sha256Value ReadHash(SqlDataReader r, int ordinal)
    {
        var bytes = (byte[])r.GetValue(ordinal);
        return bytes.Length == 32 ? Sha256Value.From(bytes) : default;
    }

    /// <summary>A staged record as stored: the record as JSON (default options, so CLR property names), carrying its number.</summary>
    internal static string StagedPayload(RealRecord record, int number) => JsonSerializer.Serialize(record with { Idx = number });

    private static TablePlan<QueueRow, QueueRow> PlanQueue(SqlConnection conn, IReadOnlyList<RealRecord> records, Merge.Result merge)
    {
        var rows = new List<QueueRow>(merge.StewardPairs.Count);
        foreach (var (a, b, score) in merge.StewardPairs)
        {
            var (x, y) = Merge.CanonicalPair(records[a], records[b]);
            rows.Add(new QueueRow(Merge.PairKey(x, y), score, x.SourceSystem, x.SourceRecordId, y.SourceSystem, y.SourceRecordId));
        }
        var stored = new Dictionary<string, QueueRow>(StringComparer.Ordinal);
        using (var cmd = new SqlCommand(
            "SELECT PairKey, Score, SourceSystemA, SourceRecordIdA, SourceSystemB, SourceRecordIdB FROM Darlastic.StewardQueue", conn) { CommandTimeout = 300 })
        using (var r = cmd.ExecuteReader())
            while (r.Read())
                stored[r.GetString(0)] = new QueueRow(r.GetString(0), r.GetFloat(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5));
        return Compare(rows, q => q.PairKey, stored, (was, q) => Same(was.Score, q.Score)
            && was.SourceSystemA == q.SourceSystemA && was.SourceRecordIdA == q.SourceRecordIdA
            && was.SourceSystemB == q.SourceSystemB && was.SourceRecordIdB == q.SourceRecordIdB);
    }

    private static TablePlan<CatalogRow, CatalogRow> PlanCatalog(SqlConnection conn, IReadOnlyList<RealRecord> records, Merge.Result merge)
    {
        var rows = new List<CatalogRow>(merge.Catalog.Count);
        foreach (var e in merge.Catalog)
        {
            var (x, y) = Merge.CanonicalPair(records[e.A], records[e.B]);
            rows.Add(new CatalogRow(Merge.PairKey(x, y), e.Score, (long)e.Cats, (long)e.Flags,
                x.SourceSystem, x.SourceRecordId, y.SourceSystem, y.SourceRecordId));
        }
        var stored = new Dictionary<string, CatalogRow>(StringComparer.Ordinal);
        using (var cmd = new SqlCommand(
            "SELECT PairKey, Score, Categories, Flags, SourceSystemA, SourceRecordIdA, SourceSystemB, SourceRecordIdB FROM Darlastic.CaseCatalog", conn) { CommandTimeout = 300 })
        using (var r = cmd.ExecuteReader())
            while (r.Read())
                stored[r.GetString(0)] = new CatalogRow(r.GetString(0), r.GetFloat(1), r.GetInt64(2), r.GetInt64(3),
                    r.GetString(4), r.GetString(5), r.GetString(6), r.GetString(7));
        return Compare(rows, c => c.PairKey, stored, (was, c) => Same(was.Score, c.Score)
            && was.Categories == c.Categories && was.Flags == c.Flags
            && was.SourceSystemA == c.SourceSystemA && was.SourceRecordIdA == c.SourceRecordIdA
            && was.SourceSystemB == c.SourceSystemB && was.SourceRecordIdB == c.SourceRecordIdB);
    }

    /// <summary>Exact counts, every category always written (a missing row reads as "not measured").</summary>
    private static TablePlan<CategoryCountRow, CategoryCountRow> PlanCategoryCounts(SqlConnection conn, Merge.Result merge)
    {
        var sampled = new Dictionary<CaseCat, int>();
        foreach (var e in merge.Catalog)
            foreach (var c in CaseCategories.All)
                if ((e.Cats & c) != 0) sampled[c] = sampled.GetValueOrDefault(c) + 1;
        var rows = CaseCategories.All
            .Select(c => new CategoryCountRow(c.ToString(), merge.CategoryCounts.GetValueOrDefault(c), sampled.GetValueOrDefault(c)))
            .ToList();
        var stored = new Dictionary<string, CategoryCountRow>(StringComparer.Ordinal);
        using (var cmd = new SqlCommand("SELECT Category, Total, Sampled FROM Darlastic.CaseCategoryCount", conn))
        using (var r = cmd.ExecuteReader())
            while (r.Read())
                stored[r.GetString(0)] = new CategoryCountRow(r.GetString(0), r.GetInt64(1), r.GetInt32(2));
        return Compare(rows, c => c.Category, stored, (was, c) => was.Total == c.Total && was.Sampled == c.Sampled);
    }

    /// <summary>
    /// Every auto-merge edge, keyed by its two records (the walk meets a pair once, so a run has one edge per pair).
    /// An unchanged edge keeps its <c>EdgeID</c>; a new one is appended in the run's edge order. Stored edges whose
    /// records are not both in this run go. Two stored edges for one pair, or two edges for one pair in this run,
    /// rewrite the table.
    /// </summary>
    private static TablePlan<EdgeRow, StoredEdge> PlanEdges(SqlConnection conn, IReadOnlyList<RealRecord> records, Merge.Result merge,
        Dictionary<(string, string), int> indexOf, Func<int, long> identityOfRoot, Func<int, int> rootOf)
    {
        var rows = new List<EdgeRow>(merge.AutoMergeEdgeList.Count);
        var pairs = new HashSet<long>(merge.AutoMergeEdgeList.Count);
        bool rewrite = false;
        foreach (var e in merge.AutoMergeEdgeList)
        {
            long pair = PairOf(e.A, e.B);
            if (!pairs.Add(pair)) rewrite = true;
            // Both endpoints are in one cluster by construction (the edge is what unioned them).
            var (x, y) = Merge.CanonicalPair(records[e.A], records[e.B]);
            rows.Add(new EdgeRow(pair, identityOfRoot(rootOf(e.A)), x.SourceSystem, x.SourceRecordId, y.SourceSystem, y.SourceRecordId,
                e.Score, (long)e.Flags));
        }

        var stored = new Dictionary<long, StoredEdge>();
        var gone = new List<StoredEdge>();
        using (var cmd = new SqlCommand(
            "SELECT EdgeID, IdentityID, SourceSystemA, SourceRecordIdA, SourceSystemB, SourceRecordIdB, Score, Flags FROM Darlastic.IdentityEdge", conn)
            { CommandTimeout = 300 })
        using (var r = cmd.ExecuteReader())
            while (r.Read())
            {
                var edge = new StoredEdge(r.GetInt64(0), r.GetInt64(1), r.GetFloat(6), r.GetInt64(7));
                if (indexOf.TryGetValue((r.GetString(2), r.GetString(3)), out int a) && indexOf.TryGetValue((r.GetString(4), r.GetString(5)), out int b))
                {
                    if (!stored.TryAdd(PairOf(a, b), edge)) rewrite = true;
                }
                else gone.Add(edge);
            }
        return Compare(rows, e => e.Pair, stored,
            (was, e) => was.IdentityId == e.IdentityId && Same(was.Score, e.Score) && was.Flags == e.Flags, gone, rewrite);
    }

    private static TablePlan<SummaryRow, SummaryRow> PlanSummaries(SqlConnection conn, List<(long Id, int Members, int Sources, string Name, long Cats)> summaries)
    {
        var rows = summaries.Select(s => new SummaryRow(s.Id, s.Members, s.Sources, s.Name.Length > 400 ? s.Name[..400] : s.Name, s.Cats)).ToList();
        var stored = new Dictionary<long, SummaryRow>();
        using (var cmd = new SqlCommand("SELECT IdentityID, MemberCount, SourceCount, GoldenName, Categories FROM Darlastic.IdentitySummary", conn)
            { CommandTimeout = 300 })
        using (var r = cmd.ExecuteReader())
            while (r.Read())
                stored[r.GetInt64(0)] = new SummaryRow(r.GetInt64(0), r.GetInt32(1), r.GetInt32(2), r.IsDBNull(3) ? null : r.GetString(3), r.GetInt64(4));
        return Compare(rows, s => s.IdentityId, stored, (was, s) => was.Members == s.Members && was.Sources == s.Sources
            && string.Equals(was.Name, s.Name, StringComparison.Ordinal) && was.Categories == s.Categories);
    }

    // ------------------------------------------------------------------ apply, inside the resolve's transaction

    private static void WriteDerivedTables(SqlConnection conn, SqlTransaction tx, DerivedPlan plan, int runId)
    {
        WriteStewardRecords(conn, tx, plan, runId);
        WriteQueue(conn, tx, plan.StewardQueue, runId);
        WriteEdges(conn, tx, plan.IdentityEdge, runId);
        WriteCatalog(conn, tx, plan.CaseCatalog, runId);
        WriteCategoryCounts(conn, tx, plan.CaseCategoryCount, runId);
        WriteSummaries(conn, tx, plan.IdentitySummary, runId);
    }

    private const string RecordKey = $"SourceSystem NVARCHAR(64) COLLATE {KeyCollation} NOT NULL, SourceRecordId NVARCHAR(64) COLLATE {KeyCollation} NOT NULL";
    private const string PairKeyColumn = $"PairKey NVARCHAR(300) COLLATE {KeyCollation} NOT NULL";
    private const string Sides = $"SourceSystemA NVARCHAR(64) COLLATE {KeyCollation} NOT NULL, SourceRecordIdA NVARCHAR(64) COLLATE {KeyCollation} NOT NULL, " +
                                 $"SourceSystemB NVARCHAR(64) COLLATE {KeyCollation} NOT NULL, SourceRecordIdB NVARCHAR(64) COLLATE {KeyCollation} NOT NULL";

    private static void WriteStewardRecords(SqlConnection conn, SqlTransaction tx, DerivedPlan plan, int runId)
    {
        var p = plan.StewardRecord;
        var records = plan.Records;
        if (p.Rewrite) Exec(conn, tx, "DELETE FROM Darlastic.StewardRecord", 600);
        if (p.Removed.Count > 0)
        {
            var t = NewTable(("SourceSystem", typeof(string)), ("SourceRecordId", typeof(string)));
            foreach (var g in p.Removed) t.Rows.Add(g.SourceSystem, g.SourceRecordId);
            Bulk(conn, tx, t, "#StewardRecordGone", $"CREATE TABLE #StewardRecordGone ({RecordKey}, PRIMARY KEY (SourceSystem, SourceRecordId))");
            Exec(conn, tx, """
                DELETE r FROM Darlastic.StewardRecord r
                JOIN #StewardRecordGone g ON g.SourceSystem = r.SourceSystem AND g.SourceRecordId = r.SourceRecordId;
                DROP TABLE #StewardRecordGone
                """, 600);
        }
        if (p.Changed.Count > 0)
        {
            var t = NewTable(("SourceSystem", typeof(string)), ("SourceRecordId", typeof(string)), ("Payload", typeof(string)));
            foreach (var (_, row) in p.Changed)
                t.Rows.Add(records[row.Index].SourceSystem, records[row.Index].SourceRecordId, row.Payload ?? StagedPayload(records[row.Index], row.Number));
            Bulk(conn, tx, t, "#StewardRecordChanged", $"CREATE TABLE #StewardRecordChanged ({RecordKey}, Payload NVARCHAR(MAX) NOT NULL, PRIMARY KEY (SourceSystem, SourceRecordId))");
            Exec(conn, tx, $"""
                UPDATE r SET Payload = c.Payload, RunID = {runId} FROM Darlastic.StewardRecord r
                JOIN #StewardRecordChanged c ON c.SourceSystem = r.SourceSystem AND c.SourceRecordId = r.SourceRecordId;
                DROP TABLE #StewardRecordChanged
                """, 600);
        }
        if (p.Added.Count > 0)
        {
            var t = NewTable(("SourceSystem", typeof(string)), ("SourceRecordId", typeof(string)), ("RunID", typeof(int)), ("Payload", typeof(string)));
            foreach (var row in p.Added)
            {
                var r = records[row.Index];
                t.Rows.Add(r.SourceSystem, r.SourceRecordId, runId, row.Payload ?? StagedPayload(r, row.Number));
            }
            BulkInto(conn, tx, t, "Darlastic.StewardRecord");
        }
    }

    private static void WriteQueue(SqlConnection conn, SqlTransaction tx, TablePlan<QueueRow, QueueRow> p, int runId)
    {
        if (p.Rewrite) Exec(conn, tx, "DELETE FROM Darlastic.StewardQueue");
        if (p.Removed.Count > 0)
        {
            var t = NewTable(("PairKey", typeof(string)));
            foreach (var g in p.Removed) t.Rows.Add(g.PairKey);
            Bulk(conn, tx, t, "#QueueGone", $"CREATE TABLE #QueueGone ({PairKeyColumn} PRIMARY KEY)");
            Exec(conn, tx, "DELETE q FROM Darlastic.StewardQueue q JOIN #QueueGone g ON g.PairKey = q.PairKey; DROP TABLE #QueueGone");
        }
        if (p.Changed.Count > 0)
        {
            var t = QueueTable(p.Changed.Select(c => c.Row), runId);
            Bulk(conn, tx, t, "#QueueChanged", $"CREATE TABLE #QueueChanged ({PairKeyColumn} PRIMARY KEY, RunID INT NOT NULL, Score REAL NOT NULL, {Sides})");
            Exec(conn, tx, """
                UPDATE q SET RunID = c.RunID, Score = c.Score, SourceSystemA = c.SourceSystemA, SourceRecordIdA = c.SourceRecordIdA,
                             SourceSystemB = c.SourceSystemB, SourceRecordIdB = c.SourceRecordIdB
                FROM Darlastic.StewardQueue q JOIN #QueueChanged c ON c.PairKey = q.PairKey;
                DROP TABLE #QueueChanged
                """);
        }
        if (p.Added.Count > 0) BulkInto(conn, tx, QueueTable(p.Added, runId), "Darlastic.StewardQueue");
    }

    private static DataTable QueueTable(IEnumerable<QueueRow> rows, int runId)
    {
        var t = NewTable(("PairKey", typeof(string)), ("RunID", typeof(int)), ("Score", typeof(float)),
            ("SourceSystemA", typeof(string)), ("SourceRecordIdA", typeof(string)),
            ("SourceSystemB", typeof(string)), ("SourceRecordIdB", typeof(string)));
        foreach (var q in rows) t.Rows.Add(q.PairKey, runId, q.Score, q.SourceSystemA, q.SourceRecordIdA, q.SourceSystemB, q.SourceRecordIdB);
        return t;
    }

    private static void WriteEdges(SqlConnection conn, SqlTransaction tx, TablePlan<EdgeRow, StoredEdge> p, int runId)
    {
        if (p.Rewrite) Exec(conn, tx, "DELETE FROM Darlastic.IdentityEdge", 600);
        if (p.Removed.Count > 0)
        {
            var t = NewTable(("EdgeID", typeof(long)));
            foreach (var g in p.Removed) t.Rows.Add(g.EdgeId);
            Bulk(conn, tx, t, "#EdgeGone", "CREATE TABLE #EdgeGone (EdgeID BIGINT NOT NULL PRIMARY KEY)");
            Exec(conn, tx, "DELETE e FROM Darlastic.IdentityEdge e JOIN #EdgeGone g ON g.EdgeID = e.EdgeID; DROP TABLE #EdgeGone", 600);
        }
        if (p.Changed.Count > 0)
        {
            var t = NewTable(("EdgeID", typeof(long)), ("IdentityID", typeof(long)), ("Score", typeof(float)), ("Flags", typeof(long)));
            foreach (var (was, e) in p.Changed) t.Rows.Add(was.EdgeId, e.IdentityId, e.Score, e.Flags);
            Bulk(conn, tx, t, "#EdgeChanged", "CREATE TABLE #EdgeChanged (EdgeID BIGINT NOT NULL PRIMARY KEY, IdentityID BIGINT NOT NULL, Score REAL NOT NULL, Flags BIGINT NOT NULL)");
            Exec(conn, tx, $"""
                UPDATE e SET RunID = {runId}, IdentityID = c.IdentityID, Score = c.Score, Flags = c.Flags
                FROM Darlastic.IdentityEdge e JOIN #EdgeChanged c ON c.EdgeID = e.EdgeID;
                DROP TABLE #EdgeChanged
                """, 600);
        }
        if (p.Added.Count > 0)
        {
            // In the run's edge order: a cold table gets its EdgeIDs in that order, as it always did.
            var t = NewTable(("RunID", typeof(int)), ("IdentityID", typeof(long)),
                ("SourceSystemA", typeof(string)), ("SourceRecordIdA", typeof(string)),
                ("SourceSystemB", typeof(string)), ("SourceRecordIdB", typeof(string)),
                ("Score", typeof(float)), ("Flags", typeof(long)));
            foreach (var e in p.Added)
                t.Rows.Add(runId, e.IdentityId, e.SourceSystemA, e.SourceRecordIdA, e.SourceSystemB, e.SourceRecordIdB, e.Score, e.Flags);
            BulkInto(conn, tx, t, "Darlastic.IdentityEdge");
        }
    }

    private static void WriteCatalog(SqlConnection conn, SqlTransaction tx, TablePlan<CatalogRow, CatalogRow> p, int runId)
    {
        if (p.Rewrite) Exec(conn, tx, "DELETE FROM Darlastic.CaseCatalog");
        if (p.Removed.Count > 0)
        {
            var t = NewTable(("PairKey", typeof(string)));
            foreach (var g in p.Removed) t.Rows.Add(g.PairKey);
            Bulk(conn, tx, t, "#CatalogGone", $"CREATE TABLE #CatalogGone ({PairKeyColumn} PRIMARY KEY)");
            Exec(conn, tx, "DELETE c FROM Darlastic.CaseCatalog c JOIN #CatalogGone g ON g.PairKey = c.PairKey; DROP TABLE #CatalogGone");
        }
        if (p.Changed.Count > 0)
        {
            var t = CatalogTable(p.Changed.Select(c => c.Row), runId);
            Bulk(conn, tx, t, "#CatalogChanged",
                $"CREATE TABLE #CatalogChanged ({PairKeyColumn} PRIMARY KEY, RunID INT NOT NULL, Score REAL NOT NULL, Categories BIGINT NOT NULL, Flags BIGINT NOT NULL, {Sides})");
            Exec(conn, tx, """
                UPDATE k SET RunID = c.RunID, Score = c.Score, Categories = c.Categories, Flags = c.Flags,
                             SourceSystemA = c.SourceSystemA, SourceRecordIdA = c.SourceRecordIdA,
                             SourceSystemB = c.SourceSystemB, SourceRecordIdB = c.SourceRecordIdB
                FROM Darlastic.CaseCatalog k JOIN #CatalogChanged c ON c.PairKey = k.PairKey;
                DROP TABLE #CatalogChanged
                """);
        }
        if (p.Added.Count > 0) BulkInto(conn, tx, CatalogTable(p.Added, runId), "Darlastic.CaseCatalog");
    }

    private static DataTable CatalogTable(IEnumerable<CatalogRow> rows, int runId)
    {
        var t = NewTable(("PairKey", typeof(string)), ("RunID", typeof(int)), ("Score", typeof(float)),
            ("Categories", typeof(long)), ("Flags", typeof(long)),
            ("SourceSystemA", typeof(string)), ("SourceRecordIdA", typeof(string)),
            ("SourceSystemB", typeof(string)), ("SourceRecordIdB", typeof(string)));
        foreach (var c in rows)
            t.Rows.Add(c.PairKey, runId, c.Score, c.Categories, c.Flags, c.SourceSystemA, c.SourceRecordIdA, c.SourceSystemB, c.SourceRecordIdB);
        return t;
    }

    private static void WriteCategoryCounts(SqlConnection conn, SqlTransaction tx, TablePlan<CategoryCountRow, CategoryCountRow> p, int runId)
    {
        if (p.Rewrite) Exec(conn, tx, "DELETE FROM Darlastic.CaseCategoryCount");
        foreach (var g in p.Removed)
        {
            using var cmd = new SqlCommand("DELETE FROM Darlastic.CaseCategoryCount WHERE Category = @c", conn, tx);
            cmd.Parameters.AddWithValue("@c", g.Category);
            cmd.ExecuteNonQuery();
        }
        foreach (var (_, c) in p.Changed)
        {
            using var cmd = new SqlCommand("UPDATE Darlastic.CaseCategoryCount SET RunID = @run, Total = @t, Sampled = @s WHERE Category = @c", conn, tx);
            cmd.Parameters.AddWithValue("@run", runId);
            cmd.Parameters.AddWithValue("@t", c.Total);
            cmd.Parameters.AddWithValue("@s", c.Sampled);
            cmd.Parameters.AddWithValue("@c", c.Category);
            cmd.ExecuteNonQuery();
        }
        if (p.Added.Count > 0)
        {
            var t = NewTable(("Category", typeof(string)), ("RunID", typeof(int)), ("Total", typeof(long)), ("Sampled", typeof(int)));
            foreach (var c in p.Added) t.Rows.Add(c.Category, runId, c.Total, c.Sampled);
            BulkInto(conn, tx, t, "Darlastic.CaseCategoryCount");
        }
    }

    private static void WriteSummaries(SqlConnection conn, SqlTransaction tx, TablePlan<SummaryRow, SummaryRow> p, int runId)
    {
        if (p.Rewrite) Exec(conn, tx, "DELETE FROM Darlastic.IdentitySummary", 600);
        if (p.Removed.Count > 0)
        {
            var t = NewTable(("IdentityID", typeof(long)));
            foreach (var g in p.Removed) t.Rows.Add(g.IdentityId);
            Bulk(conn, tx, t, "#SummaryGone", "CREATE TABLE #SummaryGone (IdentityID BIGINT NOT NULL PRIMARY KEY)");
            Exec(conn, tx, "DELETE s FROM Darlastic.IdentitySummary s JOIN #SummaryGone g ON g.IdentityID = s.IdentityID; DROP TABLE #SummaryGone", 600);
        }
        if (p.Changed.Count > 0)
        {
            var t = SummaryTable(p.Changed.Select(c => c.Row), runId);
            Bulk(conn, tx, t, "#SummaryChanged",
                "CREATE TABLE #SummaryChanged (IdentityID BIGINT NOT NULL PRIMARY KEY, RunID INT NOT NULL, MemberCount INT NOT NULL, SourceCount INT NOT NULL, GoldenName NVARCHAR(400) NULL, Categories BIGINT NOT NULL)");
            Exec(conn, tx, """
                UPDATE s SET RunID = c.RunID, MemberCount = c.MemberCount, SourceCount = c.SourceCount, GoldenName = c.GoldenName, Categories = c.Categories
                FROM Darlastic.IdentitySummary s JOIN #SummaryChanged c ON c.IdentityID = s.IdentityID;
                DROP TABLE #SummaryChanged
                """, 600);
        }
        if (p.Added.Count > 0) BulkInto(conn, tx, SummaryTable(p.Added, runId), "Darlastic.IdentitySummary");
    }

    private static DataTable SummaryTable(IEnumerable<SummaryRow> rows, int runId)
    {
        var t = NewTable(("IdentityID", typeof(long)), ("RunID", typeof(int)),
            ("MemberCount", typeof(int)), ("SourceCount", typeof(int)),
            ("GoldenName", typeof(string)), ("Categories", typeof(long)));
        foreach (var s in rows) t.Rows.Add(s.IdentityId, runId, s.Members, s.Sources, (object?)s.Name ?? DBNull.Value, s.Categories);
        return t;
    }
}
