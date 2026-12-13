using Microsoft.EntityFrameworkCore;
using ShiftSoftware.ADP.Darlastic.Data.Entities;
using ShiftSoftware.ShiftEntity.EFCore;

namespace ShiftSoftware.ADP.Darlastic.API.Controllers;

/// <summary>
/// The steward queue as review groups, one snapshot per registry and resolve run (kept by
/// <see cref="Extensions.RegistryRunCache"/>).
///
/// <para>The queue table holds one row per uncertain record pair. A customer with many records is in many pairs, so the
/// same question came back once per pair. Here the pairs are joined by the customers their records belong to (the
/// customer numbers of the last resolve): every customer in a group is linked to another one in it by at least one
/// queued pair. The steward decides a group once.</para>
///
/// <para>A pair whose record is gone, or whose two records are already in one customer, is left out. Everything here
/// changes only when a resolve finishes, so it is read once per run: the queue and its customer numbers in one join,
/// and the record counts of the queued customers in one grouped read.</para>
/// </summary>
internal static class StewardGroupIndex
{
    public const string CacheName = "steward-groups";

    internal sealed record Pair(string PairKey, float Score, int RunID,
        string SourceSystemA, string SourceRecordIdA, string SourceSystemB, string SourceRecordIdB,
        long CustomerA, long CustomerB);

    internal sealed class Group
    {
        /// <summary>The lowest customer number in the group.</summary>
        public required long Id { get; init; }

        /// <summary>Largest customer first (most records), then by number.</summary>
        public required long[] Customers { get; init; }

        public required List<Pair> Pairs { get; init; }
        public required float MaxScore { get; init; }
        public required float MinScore { get; init; }
        public required int OldestRunID { get; init; }
        public required string[] Sources { get; init; }

        /// <summary>Live records of all the group's customers.</summary>
        public required int Records { get; init; }
    }

    internal sealed class Snapshot
    {
        /// <summary>Hardest first: strongest link, then most customers, then number.</summary>
        public required List<Group> Groups { get; init; }
        public required Dictionary<long, Group> ByCustomer { get; init; }
        public required Dictionary<long, int> RecordCount { get; init; }
        public required Dictionary<int, DateTime?> RunFinished { get; init; }
        public required string[] Sources { get; init; }
        public required int Pairs { get; init; }
    }

    public static async Task<Snapshot> BuildAsync(ShiftDbContext db, CancellationToken ct)
    {
        var profiles = db.Set<SourceProfile>().AsNoTracking();
        var queue = db.Set<StewardQueueEntry>().AsNoTracking();

        var rows = await (
            from q in queue
            join a in profiles on new { S = q.SourceSystemA, R = q.SourceRecordIdA } equals new { S = a.SourceSystem, R = a.SourceRecordId }
            join b in profiles on new { S = q.SourceSystemB, R = q.SourceRecordIdB } equals new { S = b.SourceSystem, R = b.SourceRecordId }
            where !a.Removed && !b.Removed && a.IdentityID != b.IdentityID
            select new Pair(q.PairKey, q.Score, q.RunID, q.SourceSystemA, q.SourceRecordIdA, q.SourceSystemB, q.SourceRecordIdB,
                a.IdentityID, b.IdentityID))
            .ToListAsync(ct);

        var queuedA = from q in queue
                      join a in profiles on new { S = q.SourceSystemA, R = q.SourceRecordIdA } equals new { S = a.SourceSystem, R = a.SourceRecordId }
                      select a.IdentityID;
        var queuedB = from q in queue
                      join b in profiles on new { S = q.SourceSystemB, R = q.SourceRecordIdB } equals new { S = b.SourceSystem, R = b.SourceRecordId }
                      select b.IdentityID;
        var queuedCustomers = queuedA.Union(queuedB);
        var counts = await profiles
            .Where(p => !p.Removed && queuedCustomers.Contains(p.IdentityID))
            .GroupBy(p => p.IdentityID)
            .Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Key, x => x.Count, ct);

        var runIds = rows.Select(r => r.RunID).Distinct().ToList();
        var finished = await db.Set<ResolveRun>().AsNoTracking()
            .Where(r => runIds.Contains(r.RunID))
            .Select(r => new { r.RunID, At = r.FinishedUtc ?? r.StartedUtc })
            .ToDictionaryAsync(r => r.RunID, r => (DateTime?)r.At, ct);

        return Build(rows, counts, finished);
    }

    /// <summary>The groups of <paramref name="pairs"/>: customers joined by union-find over the pairs.</summary>
    internal static Snapshot Build(IReadOnlyList<Pair> pairs, IReadOnlyDictionary<long, int> recordCount,
        Dictionary<int, DateTime?> runFinished)
    {
        var parent = new Dictionary<long, long>();
        long Find(long x)
        {
            if (!parent.TryGetValue(x, out var p)) { parent[x] = x; return x; }
            while (p != x)
            {
                var up = parent[p];
                parent[x] = up;
                x = p;
                p = up;
            }
            return x;
        }
        foreach (var p in pairs)
        {
            long ra = Find(p.CustomerA), rb = Find(p.CustomerB);
            if (ra != rb) parent[Math.Max(ra, rb)] = Math.Min(ra, rb);
        }

        var groups = new List<Group>();
        var byCustomer = new Dictionary<long, Group>();
        foreach (var members in pairs.GroupBy(p => Find(p.CustomerA)))
        {
            var list = members.ToList();
            var customers = list.SelectMany(p => new[] { p.CustomerA, p.CustomerB }).Distinct()
                .OrderByDescending(c => recordCount.GetValueOrDefault(c)).ThenBy(c => c).ToArray();
            var group = new Group
            {
                Id = customers.Min(),
                Customers = customers,
                Pairs = [.. list.OrderByDescending(p => p.Score).ThenBy(p => p.PairKey, StringComparer.Ordinal)],
                MaxScore = list.Max(p => p.Score),
                MinScore = list.Min(p => p.Score),
                OldestRunID = list.Min(p => p.RunID),
                Sources = [.. list.SelectMany(p => new[] { p.SourceSystemA, p.SourceSystemB }).Distinct(StringComparer.OrdinalIgnoreCase)
                    .Order(StringComparer.OrdinalIgnoreCase)],
                Records = customers.Sum(c => recordCount.GetValueOrDefault(c)),
            };
            groups.Add(group);
            foreach (var c in customers) byCustomer[c] = group;
        }

        groups.Sort((x, y) =>
        {
            int c = y.MaxScore.CompareTo(x.MaxScore);
            if (c == 0) c = y.Customers.Length.CompareTo(x.Customers.Length);
            return c != 0 ? c : x.Id.CompareTo(y.Id);
        });

        return new Snapshot
        {
            Groups = groups,
            ByCustomer = byCustomer,
            RecordCount = new Dictionary<long, int>(recordCount),
            RunFinished = runFinished,
            Sources = [.. groups.SelectMany(g => g.Sources).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)],
            Pairs = pairs.Count,
        };
    }
}
