using System.Text;

namespace ShiftSoftware.ADP.Darlastic.Engine;

/// <summary>
/// Turns scored pairs into actual identities: union-find clusters the auto-merge edges, then
/// emits identity rows, source_profile→identity backlinks, and a survived golden_attribute
/// projection — i.e. the merges you can browse in Postgres. Auto-merge only (>= threshold);
/// steward-band pairs are intentionally NOT merged (they are the Phase 5 queue).
/// </summary>
public static class Merge
{
    /// <summary>Path-halving find + union-by-rank, extracted so the case browser's single-pass
    /// walk (score + flags + index + cluster in one sweep) reuses the EXACT clustering algorithm.
    /// Union order determines roots; callers must walk pairs in the same order for identical ids.</summary>
    public sealed class UnionFind
    {
        public readonly int[] Parent;
        private readonly int[] _rank;
        public UnionFind(int n)
        {
            Parent = new int[n];
            _rank = new int[n];
            for (int i = 0; i < n; i++) Parent[i] = i;
        }
        public int Find(int x)
        {
            var p = Parent;
            while (p[x] != x) { p[x] = p[p[x]]; x = p[x]; }
            return x;
        }
        public bool Union(int a, int b)
        {
            int ra = Find(a), rb = Find(b);
            if (ra == rb) return false;
            if (_rank[ra] < _rank[rb]) (ra, rb) = (rb, ra);
            Parent[rb] = ra;
            if (_rank[ra] == _rank[rb]) _rank[ra]++;
            return true;
        }
    }

    public sealed class Result
    {
        public int[] Parent = [];
        public int IdentityCount, MultiRecordIdentities, AutoMergeEdges, LargestCluster;
        public Dictionary<int, int> ClusterSizeHistogram = new(); // size -> #clusters
        /// <summary>Pairs in the steward band [0.80, threshold) — genuine uncertainty, the Phase 5
        /// queue. Collected here (the only full pair walk a resolve does) so the registry can
        /// PERSIST the queue and a steward surface can serve it without re-scoring the corpus.</summary>
        public List<(int A, int B, float Score)> StewardPairs = [];

        /// <summary>Edges unioned because a steward said "same", not because the score cleared the
        /// line — the human's contribution to this run's clustering, worth reporting separately so
        /// a resolve's metrics never credit the matcher for a person's judgement.</summary>
        public int StewardForcedEdges;
        /// <summary>Auto-merge edges dropped because a steward said "different".</summary>
        public int StewardVetoedEdges;
        /// <summary>Band pairs kept out of the queue because they were already decided.</summary>
        public int StewardSuppressedPairs;
        /// <summary>Active constraints that matched no candidate pair this run — the source record
        /// went away, or blocking no longer brings the two together. Surfaced because a constraint
        /// set that silently stops applying is indistinguishable from one that never worked.</summary>
        public int StewardUnmatchedConstraints;

        /// <summary>Flags.ConflictAwareClustering: candidate pairs the matcher itself judged to be two
        /// people (the cannot-link constraints), and the auto-merge edges skipped because applying them
        /// would have put such a pair into one identity. Both 0 when the option is off.</summary>
        public int CannotLinkPairs, ConflictBlockedEdges;

        /// <summary>Steward decisions about people (<see cref="StewardVerdict.SameSet"/>, <see cref="StewardVerdict.SeparateSet"/>):
        /// how many were applied, how many were not applied because an older decision contradicts them, and how many
        /// apply to nothing this run (their records are gone).</summary>
        public int StewardSetsApplied, StewardSetConflicts, StewardSetUnmatched;
        /// <summary>The steward actions (batches) with a decision about people that was not applied: contradicted by an
        /// older decision, or with nothing left to apply to. Their values are not applied either.</summary>
        public HashSet<long> StewardBatchesNotApplied = [];
        /// <summary>The steward actions with a decision about people that this run contradicted (a subset of
        /// <see cref="StewardBatchesNotApplied"/>).</summary>
        public HashSet<long> StewardBatchesInConflict = [];
        /// <summary><see cref="StewardConstraints.LoadedUpTo"/> of the decisions this run applied.</summary>
        public long? StewardDecisionsLoadedUpTo;
        /// <summary>Band pairs kept out of the queue because a decision about people keeps their two customers apart
        /// (also counted in <see cref="StewardSuppressedPairs"/>).</summary>
        public int StewardHeldApartPairs;

        // ---------------------------------------------------------------- case evidence
        // The resolve's pair walk is the ONLY pass that sees the whole corpus. Everything below is
        // collected during it because no later query can recover it: a surface that re-derives
        // categories from the persisted queue sees the queue's neighbourhood (~10⁴ records) and
        // reports it as the corpus (~10⁶) — measured 2026-07-29, where the browsable auto-merge
        // count read 13,591 against the 437,238 that actually fired.

        /// <summary>Every auto-merge edge, with the flags that justified it — the record of HOW each
        /// identity was assembled. Deliberately not sampled: dropping edges makes assembly a guess.</summary>
        public List<MergeEdge> AutoMergeEdgeList = [];

        /// <summary>Exact corpus-wide count per category. Always complete, never sampled — the size
        /// of a category is the one thing a browsing surface must not under-report.</summary>
        public Dictionary<CaseCat, long> CategoryCounts = [];

        /// <summary>A capped, browsable sample per category. The counts above say how big a category
        /// is; these let you look inside it.</summary>
        public List<CatalogEntry> Catalog = [];

        /// <summary>The per-category cap applied to <see cref="Catalog"/>. Recorded so a surface can
        /// say "showing 500 of 437,238" instead of implying it holds everything.</summary>
        public int CatalogCap;

        /// <summary>
        /// Per record index, the <see cref="GoldenReason"/> bits the pair walk established for it —
        /// how its auto-merge edges were justified, whether it is queued, and what its categorised
        /// pairs say about its customer. A golden's reasons are the OR over its members.
        ///
        /// <para>Null unless the walk was asked for per-golden evidence. Its presence is also what
        /// tells the registry to stage evidence for every identity and record rather than only the
        /// multi-record identities and the queued or catalogued records.</para>
        /// </summary>
        public long[]? RecordReasons;

        /// <summary>
        /// The match configuration the walk scored with (<see cref="MatchSettings.Current"/> when it
        /// began). The registry records it with the run, so a surface that re-scores one of this run's
        /// pairs later — in another process — can score it the way this run did. Null for a result
        /// built by hand.
        /// </summary>
        public MatchSettings? Settings;
    }

    /// <summary>One auto-merge edge: two records joined, and the evidence that joined them.</summary>
    public readonly record struct MergeEdge(int A, int B, float Score, MatchFlags Flags);

    /// <summary>One catalogued case — a decision-relevant pair with its category tags.</summary>
    public readonly record struct CatalogEntry(int A, int B, float Score, MatchFlags Flags, CaseCat Cats);

    /// <summary>The steward band's lower edge — pairs at or above it (but below auto-merge) queue
    /// for human adjudication.</summary>
    public const double StewardThreshold = 0.80;

    /// <summary>
    /// Cases retained per category for browsing. Counts stay exact regardless; this bounds only
    /// what a human can click into.
    ///
    /// <para><b>The sample is first-encountered, not random.</b> Block order is deterministic, so
    /// the sample is reproducible run-to-run (which the zero-delta acceptance requires — a random
    /// sample would rewrite this table every run and make write volume useless as a health metric).
    /// The cost is that the sample is biased by blocking order, not representative. That is the
    /// right trade for "show me examples of this category"; it is the wrong basis for any statistic,
    /// which is why the counts are kept separately and exactly.</para>
    /// </summary>
    public const int DefaultCatalogCap = 500;

    /// <summary>The canonical key for a record pair: "src:id~src:id", ordered so either argument
    /// order yields the same string. THE identifier for a pair across the whole system — the
    /// persisted queue, the case browser's audit rows, and the steward decisions the engine
    /// replays all key on this, and they must be built here so the formats cannot drift.</summary>
    public static string PairKey(RealRecord a, RealRecord b)
    {
        var (x, y) = CanonicalPair(a, b);
        return $"{x.SourceSystem}:{x.SourceRecordId}~{y.SourceSystem}:{y.SourceRecordId}";
    }

    /// <summary>Canonical (stable) ordering of a record pair — ordinal by source, then record id.</summary>
    public static (RealRecord X, RealRecord Y) CanonicalPair(RealRecord a, RealRecord b)
    {
        int c = string.CompareOrdinal(a.SourceSystem, b.SourceSystem);
        if (c == 0) c = string.CompareOrdinal(a.SourceRecordId, b.SourceRecordId);
        return c <= 0 ? (a, b) : (b, a);
    }

    /// <summary>
    /// Exhaustive merge: walk the blocks, union every pair scoring >= threshold. The earlier
    /// scoring pass only kept a per-band SAMPLE, so we re-score here for a faithful clustering
    /// (the score function is cheap and deterministic).
    ///
    /// <para><paramref name="constraints"/> carries the steward verdicts this run must honor (see
    /// <see cref="StewardConstraints"/>). They are resolved to record INDICES once, up front, so
    /// the inner loop — which runs into the tens of millions of pairs — stays a packed-long set
    /// probe and never builds a pair-key string per candidate.</para>
    ///
    /// <para><paramref name="perGoldenEvidence"/> (off by default) additionally fills
    /// <see cref="Result.RecordReasons"/>, which is what lets a browsing surface list one row per
    /// golden customer with plain reasons. Off, the walk does exactly what it did before the
    /// parameter existed: clustering, queue, catalog and counts are identical either way; on, it
    /// keeps the few categorised pairs that say something about customers (see
    /// <see cref="GoldenReasons.RelationshipCats"/>) and folds them in once the clustering is
    /// final. <paramref name="evidenceOptions"/> (defaults when null) words those reasons; it changes
    /// nothing without per-golden evidence.</para>
    ///
    /// <para><paramref name="pairWalk"/> (null: <see cref="PairWalkOptions.Default"/>, every core) sets how many
    /// threads score the candidate pairs. Every pair is still met, de-duplicated and handed on in block order on
    /// the calling thread, so the result is the same for every value.</para>
    /// </summary>
    public static Result ClusterFromBlocks(IReadOnlyList<RealRecord> records, RealMatcher.BlockingResult blocking,
        double mergeThreshold = 0.90, StewardConstraints? constraints = null,
        int catalogCap = DefaultCatalogCap, bool perGoldenEvidence = false, GoldenEvidenceOptions? evidenceOptions = null,
        PairWalkOptions? pairWalk = null)
    {
        var walk = pairWalk ?? PairWalkOptions.Default;
        ArgumentOutOfRangeException.ThrowIfLessThan(walk.MaxDegreeOfParallelism, 1, nameof(pairWalk));
        int n = records.Count;
        var uf = new UnionFind(n);
        var settings = MatchSettings.Current;

        // Resolve pair-key constraints to packed index pairs. Records are keyed by (source, id);
        // a decision naming a record this run didn't load simply doesn't apply — counted, not fatal,
        // because sources legitimately come and go between runs.
        var forcedMerge = new List<(int A, int B)>();
        var forcedSeparate = new HashSet<long>();
        var decided = new HashSet<long>();
        int unmatched = 0;
        // Decisions about people, as record indices, oldest first. A record this run did not load is left out; a
        // decision left with nothing to apply is counted.
        var sets = new List<(long Batch, bool Separate, int[][] Persons)>();
        var notApplied = new HashSet<long>();
        var inConflict = new HashSet<long>();
        int setUnmatched = 0;
        if (constraints is not null && !constraints.IsEmpty)
        {
            var byKey = new Dictionary<(string, string), int>(records.Count);
            for (int i = 0; i < records.Count; i++) byKey[(records[i].SourceSystem, records[i].SourceRecordId)] = i;

            foreach (var d in constraints.SetDecisions)
            {
                var persons = d.Persons
                    .Select(p => p.Select(k => byKey.TryGetValue(k, out var i) ? i : -1).Where(i => i >= 0).Distinct().Order().ToArray())
                    .Where(p => p.Length > 0)
                    .ToArray();
                bool applies = d.Separate ? persons.Length >= 2 : persons.Length == 1 && persons[0].Length >= 2;
                if (applies) sets.Add((d.BatchId, d.Separate, persons));
                else { setUnmatched++; notApplied.Add(d.BatchId); }
            }

            foreach (var pairKey in constraints.DecidedPairKeys)
            {
                if (!TryResolvePair(pairKey, byKey, out int a, out int b)) { unmatched++; continue; }
                long packed = ((long)a << 32) | (uint)b;
                decided.Add(packed);
                if (constraints.ForcesSeparate(pairKey)) forcedSeparate.Add(packed);
                else forcedMerge.Add((a, b));
            }
        }

        long edges = 0;
        int vetoed = 0, suppressed = 0;
        var steward = new List<(int, int, float)>();

        // Flags.ConflictAwareClustering: the walk only COLLECTS auto-merge edges and the matcher's own
        // "two people" verdicts; the unions happen after it, strongest edge first, refusing any union
        // that would join a cannot-link pair. Off, the walk unions in place exactly as before.
        // A steward decision that people are different needs the same path, with or without the option: the
        // matcher's own verdicts become cannot-links only under the option, the steward's always.
        bool matcherCannotLink = Flags.ConflictAwareClustering;
        bool conflictAware = matcherCannotLink || sets.Any(x => x.Separate);
        var deferred = conflictAware ? new List<(int A, int B, double Score, MatchFlags Flags)>() : null;
        var cannotLink = conflictAware ? new Dictionary<int, List<int>>() : null;
        int cannotLinkPairs = 0;
        // A steward's "different" is the strongest such verdict: under the option it also keeps the
        // pair from being chained together through third records, not only off this one edge.
        if (matcherCannotLink)
            foreach (var packed in forcedSeparate.OrderBy(p => p))
                AddCannotLink((int)(packed >> 32), (int)(uint)packed);

        void AddCannotLink(int a, int b)
        {
            (cannotLink!.TryGetValue(a, out var la) ? la : cannotLink[a] = []).Add(b);
            (cannotLink.TryGetValue(b, out var lb) ? lb : cannotLink[b] = []).Add(a);
            cannotLinkPairs++;
        }

        // Case evidence, collected in this same walk. The flags overload of Score costs nothing —
        // MatchFlags are bit-ors already set on ScoreCore's own path — so categorising here is a
        // dictionary bump per decision-relevant pair, not a second scoring pass.
        var mergeEdges = new List<MergeEdge>(1 << 16);
        var catCounts = new Dictionary<CaseCat, long>(CaseCategories.All.Length);
        var catKept = new Dictionary<CaseCat, int>(CaseCategories.All.Length);
        var catalog = new List<CatalogEntry>(1 << 13);
        foreach (var c in CaseCategories.All) { catCounts[c] = 0; catKept[c] = 0; }
        // Pairs whose categories describe the customers, kept only for per-golden evidence. Whether
        // the two records end up in one customer is not known until the walk is over.
        var relationshipPairs = perGoldenEvidence ? new List<(int A, int B, CaseCat Cats)>() : null;

        // The walk: meet every candidate pair in block order and keep the first meeting of each, a stage at a
        // time; score the stage on the walk's threads; then take its pairs in walk order. The candidate slots bound
        // the unique pairs, which sizes the set and the stage.
        long slots = 0;
        foreach (var block in blocking.Blocks) slots += (long)block.Count * (block.Count - 1) / 2;
        var seen = new PairSet(slots);
        var stage = new PairStage((int)Math.Clamp(slots, 1, walk.StagePairs));

        foreach (var block in blocking.Blocks)
            for (int i = 0; i < block.Count; i++)
                for (int j = i + 1; j < block.Count; j++)
                {
                    int a = Math.Min(block[i], block[j]), b = Math.Max(block[i], block[j]);
                    if (a == b) continue;
                    long packed = ((long)a << 32) | (uint)b;
                    if (!seen.Add(packed)) continue;
                    if (stage.Add(packed)) ScoreAndTakeStage();
                }
        ScoreAndTakeStage();

        void ScoreAndTakeStage()
        {
            stage.Score(records, settings, walk.MaxDegreeOfParallelism, walk.Grain);
            for (int k = 0; k < stage.Count; k++)
            {
                long packed = stage.Pairs[k];
                int a = (int)(packed >> 32), b = (int)(uint)packed;
                double s = stage.Scores[k];
                var flags = stage.PairFlags[k];
                var cats = stage.Categories[k];
                if (cats != CaseCat.None)
                {
                    // Count every category the pair carries; retain the pair if ANY of its
                    // categories still has room. A pair kept for one category carries its other
                    // tags along, so a rare category riding on a common one stays reachable.
                    bool keep = false;
                    foreach (var c in CaseCategories.All)
                        if ((cats & c) != 0)
                        {
                            catCounts[c]++;
                            if (catKept[c] < catalogCap) { catKept[c]++; keep = true; }
                        }
                    if (keep) catalog.Add(new CatalogEntry(a, b, (float)s, flags, cats));
                    if (relationshipPairs is not null && (cats & GoldenReasons.RelationshipCats) != 0)
                        relationshipPairs.Add((a, b, cats));
                }

                if (matcherCannotLink && (flags & CannotLinkFlags) != 0) AddCannotLink(a, b);

                if (s >= mergeThreshold)
                {
                    // A steward who said "different" outranks the score on THIS edge.
                    if (forcedSeparate.Contains(packed)) { vetoed++; continue; }
                    if (deferred is not null) { deferred.Add((a, b, s, flags)); continue; }
                    uf.Union(a, b); edges++;
                    // Recorded even when the Union is redundant (both already joined via a
                    // third record): corroborating edges are evidence a steward reads, and
                    // dropping them would misrepresent how strongly a cluster is held together.
                    mergeEdges.Add(new MergeEdge(a, b, (float)s, flags));
                }
                else if (s >= StewardThreshold)
                {
                    if (decided.Contains(packed)) { suppressed++; continue; }
                    steward.Add((a, b, (float)s));
                }
            }
            stage.Count = 0;
        }

        // Steward "same" verdicts union AFTER the score walk and BEFORE the transitive filter
        // below, so a pair the steward settled also settles every band pair it transitively
        // resolves — the human's decision propagates exactly as an auto-merge edge would.
        // Under conflict-aware clustering they go first: a human verdict is not subject to the
        // matcher's constraints, and the constrained edges then see the clusters it made.
        foreach (var (a, b) in forcedMerge) if (uf.Union(a, b)) edges++;

        // Decisions about people, oldest first, after the pair verdicts and before the constrained edges. A decision
        // that an older one contradicts (a "same" that would join people kept apart, a "different" between records
        // already joined) is not applied, and counted.
        var apart = sets.Count > 0 ? new PeopleApart() : null;
        var joinedByReviewer = new List<int[]>();
        int setsApplied = 0, setConflicts = 0;
        // A steward's pair verdict "different" holds against a later "same person" too.
        var pairApart = forcedSeparate.Select(p => ((int)(p >> 32), (int)(uint)p)).ToList();
        foreach (var (batch, separate, persons) in sets)
        {
            bool ok = separate ? apart!.TryKeepApart(uf, persons) : apart!.TryJoin(uf, persons[0], pairApart, ref edges);
            if (!ok) { setConflicts++; notApplied.Add(batch); inConflict.Add(batch); continue; }
            setsApplied++;
            if (!separate) joinedByReviewer.Add(persons[0]);
        }

        int blocked = deferred is null ? 0 : UnionWithCannotLink(uf, deferred, cannotLink!, mergeEdges, ref edges, apart);

        // A pair judged [0.80,0.90) can still land in the SAME identity via other edges
        // (transitive auto-merge) — that is a settled question, not steward work. Filter when
        // the union-find is final (adversarial review 2026-07-19 measured 32% of the raw band
        // already-merged on a full tenant corpus). A pair whose two customers a steward kept apart is settled too.
        int heldApart = 0;
        steward.RemoveAll(p =>
        {
            int ra = uf.Find(p.Item1), rb = uf.Find(p.Item2);
            if (ra == rb) return true;
            if (apart is null || !apart.Apart(ra, rb)) return false;
            heldApart++;
            return true;
        });

        long[]? recordReasons = null;
        if (relationshipPairs is not null)
        {
            recordReasons = new long[n];
            void Mark(int i, GoldenReason r) => recordReasons[i] |= (long)r;

            for (int i = 0; i < n; i++)
                if (records[i].IsOrgPlaceholder) Mark(i, GoldenReason.CompanyOrFleet);
            foreach (var e in mergeEdges)
            {
                var r = GoldenReasons.OfMergeEdge(e.Flags, evidenceOptions ?? GoldenEvidenceOptions.Default);
                Mark(e.A, r); Mark(e.B, r);
            }
            foreach (var (a, b) in forcedMerge) { Mark(a, GoldenReason.MergedByReviewer); Mark(b, GoldenReason.MergedByReviewer); }
            foreach (var joined in joinedByReviewer) foreach (var i in joined) Mark(i, GoldenReason.MergedByReviewer);
            foreach (var (a, b, _) in steward) { Mark(a, GoldenReason.NeedsReview); Mark(b, GoldenReason.NeedsReview); }
            foreach (var (a, b, cats) in relationshipPairs)
            {
                var r = GoldenReasons.OfPair(cats, uf.Find(a) == uf.Find(b));
                if (r == GoldenReason.None) continue;
                Mark(a, r); Mark(b, r);
            }
        }

        var parent = uf.Parent;
        var size = new Dictionary<int, int>();
        for (int i = 0; i < n; i++) { int r = uf.Find(i); size[r] = size.GetValueOrDefault(r) + 1; }

        var result = new Result
        {
            Parent = parent,
            AutoMergeEdges = (int)edges,
            IdentityCount = size.Count,
            MultiRecordIdentities = size.Values.Count(v => v > 1),
            LargestCluster = size.Count == 0 ? 0 : size.Values.Max(),
            StewardPairs = steward,
            StewardForcedEdges = forcedMerge.Count,
            StewardVetoedEdges = vetoed,
            StewardSuppressedPairs = suppressed + heldApart,
            StewardUnmatchedConstraints = unmatched,
            StewardSetsApplied = setsApplied,
            StewardSetConflicts = setConflicts,
            StewardSetUnmatched = setUnmatched,
            StewardHeldApartPairs = heldApart,
            StewardBatchesNotApplied = notApplied,
            StewardBatchesInConflict = inConflict,
            StewardDecisionsLoadedUpTo = constraints?.LoadedUpTo,
            CannotLinkPairs = cannotLinkPairs,
            ConflictBlockedEdges = blocked,
            AutoMergeEdgeList = mergeEdges,
            CategoryCounts = catCounts,
            Catalog = catalog,
            CatalogCap = catalogCap,
            RecordReasons = recordReasons,
            Settings = settings,
        };
        foreach (var v in size.Values) result.ClusterSizeHistogram[v] = result.ClusterSizeHistogram.GetValueOrDefault(v) + 1;
        return result;
    }

    /// <summary>The matcher's "two different people" verdicts — the cannot-link constraints of
    /// <see cref="Flags.ConflictAwareClustering"/>. The structured name-part conflicts only ever fire
    /// under <see cref="Flags.StructuredNames"/>, and the first-name conflict also under
    /// <see cref="Flags.DistinctGivenNames"/>.</summary>
    public const MatchFlags CannotLinkFlags = MatchFlags.NameConflictCap | MatchFlags.IdConflict
        | MatchFlags.GivenNameConflict | MatchFlags.FamilyNameConflict;

    /// <summary>
    /// Conflict-aware union (<see cref="Flags.ConflictAwareClustering"/>). Edges are applied strongest
    /// first (ties in record order, so the result is deterministic); an edge between two clusters that
    /// would put a cannot-link pair into one identity is skipped and counted. Applied and redundant
    /// edges are recorded exactly as the in-walk union records them; skipped ones are not, because they
    /// did not merge anything. The typical skip is a record with a partial name (surname only,
    /// patronymic only) whose consistent-name edges reach two relatives: it joins the cluster its
    /// strongest edge points at, and the relatives stay apart.
    /// </summary>
    private static int UnionWithCannotLink(UnionFind uf, List<(int A, int B, double Score, MatchFlags Flags)> edges,
        Dictionary<int, List<int>> cannotLink, List<MergeEdge> mergeEdges, ref long edgeCount, PeopleApart? apart = null)
    {
        edges.Sort((x, y) =>
        {
            int c = y.Score.CompareTo(x.Score);
            if (c == 0) c = x.A.CompareTo(y.A);
            return c != 0 ? c : x.B.CompareTo(y.B);
        });

        // Constrained members per current root: only records that carry a cannot-link can block.
        var constrained = new Dictionary<int, List<int>>();
        foreach (var r in cannotLink.Keys)
        {
            int root = uf.Find(r);
            (constrained.TryGetValue(root, out var l) ? l : constrained[root] = []).Add(r);
        }

        int blocked = 0;
        foreach (var (a, b, s, f) in edges)
        {
            int ra = uf.Find(a), rb = uf.Find(b);
            if (ra != rb)
            {
                if (Conflicts(ra, rb) || (apart is not null && apart.Apart(ra, rb))) { blocked++; continue; }
                uf.Union(a, b);
                int root = uf.Find(a), other = root == ra ? rb : ra;
                if (constrained.Remove(other, out var moved))
                    (constrained.TryGetValue(root, out var l) ? l : constrained[root] = []).AddRange(moved);
                apart?.Moved(root, other);
            }
            edgeCount++;
            mergeEdges.Add(new MergeEdge(a, b, (float)s, f));
        }
        return blocked;

        // A cannot-link between two clusters needs a constrained member on each side; walk the
        // smaller side's constrained members and look for a partner inside the other cluster.
        bool Conflicts(int ra, int rb)
        {
            if (!constrained.TryGetValue(ra, out var la) || !constrained.TryGetValue(rb, out var lb)) return false;
            var (members, otherRoot) = la.Count <= lb.Count ? (la, rb) : (lb, ra);
            foreach (var m in members)
                foreach (var p in cannotLink[m])
                    if (uf.Find(p) == otherRoot) return true;
            return false;
        }
    }

    /// <summary>
    /// The steward decisions that people are different, kept per current cluster while clusters are joined. Each such
    /// decision gives each of its people a mark; a cluster holds the marks of its records, and two clusters that hold
    /// different people of one decision are never joined. So a decision about a set of records costs one mark per
    /// cluster, not a constraint per record pair, and it holds through any chain of records.
    /// </summary>
    internal sealed class PeopleApart
    {
        // Per current root: decision mark -> person.
        private readonly Dictionary<int, Dictionary<int, int>> _byRoot = [];
        private int _next;

        /// <summary>Keep the given people apart from now on. False, and nothing kept, when two of them already share a
        /// cluster.</summary>
        public bool TryKeepApart(UnionFind uf, int[][] persons)
        {
            var owner = new Dictionary<int, int>();
            for (int p = 0; p < persons.Length; p++)
                foreach (var r in persons[p])
                {
                    int root = uf.Find(r);
                    if (owner.TryGetValue(root, out var q) && q != p) return false;
                    owner[root] = p;
                }
            int mark = _next++;
            foreach (var (root, p) in owner)
                (_byRoot.TryGetValue(root, out var marks) ? marks : _byRoot[root] = [])[mark] = p;
            return true;
        }

        /// <summary>Join the clusters of <paramref name="records"/>. False, and nothing joined, when that would put two
        /// people of one decision into one cluster, or the two records of a pair in <paramref name="pairsApart"/>.</summary>
        public bool TryJoin(UnionFind uf, int[] records, IReadOnlyList<(int A, int B)> pairsApart, ref long edges)
        {
            var roots = records.Select(uf.Find).ToHashSet();
            foreach (var (a, b) in pairsApart)
                if (roots.Contains(uf.Find(a)) && roots.Contains(uf.Find(b)) && uf.Find(a) != uf.Find(b)) return false;
            var seen = new Dictionary<int, int>();
            foreach (var root in roots)
                if (_byRoot.TryGetValue(root, out var marks))
                    foreach (var (mark, p) in marks)
                    {
                        if (seen.TryGetValue(mark, out var q) && q != p) return false;
                        seen[mark] = p;
                    }
            for (int i = 1; i < records.Length; i++)
            {
                int ra = uf.Find(records[0]), rb = uf.Find(records[i]);
                if (ra == rb) continue;
                uf.Union(ra, rb); edges++;
                int root = uf.Find(ra);
                Moved(root, root == ra ? rb : ra);
            }
            return true;
        }

        /// <summary>True when the clusters <paramref name="ra"/> and <paramref name="rb"/> (current roots) hold
        /// different people of one decision.</summary>
        public bool Apart(int ra, int rb)
        {
            if (!_byRoot.TryGetValue(ra, out var la) || !_byRoot.TryGetValue(rb, out var lb)) return false;
            var (small, large) = la.Count <= lb.Count ? (la, lb) : (lb, la);
            foreach (var (mark, p) in small)
                if (large.TryGetValue(mark, out var q) && q != p) return true;
            return false;
        }

        /// <summary>The cluster <paramref name="other"/> was joined into <paramref name="root"/>: its marks move.</summary>
        public void Moved(int root, int other)
        {
            if (root == other || !_byRoot.Remove(other, out var moved)) return;
            if (!_byRoot.TryGetValue(root, out var into)) { _byRoot[root] = moved; return; }
            if (into.Count < moved.Count) (into, moved) = (moved, into);
            foreach (var (mark, p) in moved) into[mark] = p;
            _byRoot[root] = into;
        }
    }

    /// <summary>
    /// Emit the merge result as SQL the load can apply: assign each cluster a deterministic
    /// identity, backlink source_profile.identity_id, and survive a golden_attribute per (identity, attr_type).
    /// Survivorship rule (spike-simple): most-frequent value wins, ties broken by longest then lexical —
    /// real engine uses P4's source-priority / confidence-recency / steward-override modes.
    /// </summary>
    public static (int Identities, int Backlinks) WriteMergeCsvs(
        IReadOnlyList<RealRecord> records, Result merge, string identityCsv, string backlinkCsv, string goldenCsv)
    {
        int Find(int x) { var p = merge.Parent; while (p[x] != x) { p[x] = p[p[x]]; x = p[x]; } return x; }

        // Stable cluster-id = smallest record index in the cluster (deterministic, reproducible).
        var clusterOf = new int[records.Count];
        for (int i = 0; i < records.Count; i++) clusterOf[i] = Find(i);

        var clusters = records.Select((r, i) => (r, root: clusterOf[i]))
                              .GroupBy(x => x.root)
                              .ToDictionary(g => g.Key, g => g.Select(x => x.r).ToList());

        using var idW = new StreamWriter(identityCsv, false, new UTF8Encoding(false));
        using var blW = new StreamWriter(backlinkCsv, false, new UTF8Encoding(false));
        using var gdW = new StreamWriter(goldenCsv, false, new UTF8Encoding(false));
        idW.WriteLine("cluster_id,kind,record_count");
        blW.WriteLine("source_system,source_record_id,cluster_id");
        gdW.WriteLine("cluster_id,attr_type,value,won_by");

        foreach (var (root, members) in clusters)
        {
            idW.WriteLine($"{root},person,{members.Count}");
            foreach (var m in members)
                blW.WriteLine($"{m.SourceSystem},{m.SourceRecordId},{root}");

            foreach (var ga in SurviveGolden(members))
                gdW.WriteLine($"{root},{ga.AttrType},{(ga.AttrType is "full_name" or "city" ? Q(ga.Value) : ga.Value)},{ga.WonBy}");
        }

        return (clusters.Count, records.Count);

        static string Q(string s) => $"\"{s.Replace("\"", "\"\"")}\"";
    }

    /// <summary>
    /// Map a canonical pair key back to the two record indices of THIS run, normalized to
    /// (min, max) index order so the result packs identically to the keys the scoring loop builds.
    /// Returns false when the key is malformed or either side names a record this run didn't load.
    /// </summary>
    private static bool TryResolvePair(string pairKey, Dictionary<(string, string), int> byKey, out int a, out int b)
    {
        a = b = -1;
        int tilde = pairKey.IndexOf('~');
        if (tilde <= 0 || tilde == pairKey.Length - 1) return false;
        if (pairKey.IndexOf('~', tilde + 1) >= 0) return false;   // ambiguous — refuse rather than guess

        if (!TrySide(pairKey.AsSpan(0, tilde), out var left)) return false;
        if (!TrySide(pairKey.AsSpan(tilde + 1), out var right)) return false;
        if (!byKey.TryGetValue(left, out int x) || !byKey.TryGetValue(right, out int y)) return false;
        if (x == y) return false;

        a = Math.Min(x, y);
        b = Math.Max(x, y);
        return true;

        // Source systems are slugs and never contain ':', so the FIRST colon splits source from id.
        static bool TrySide(ReadOnlySpan<char> side, out (string Src, string Id) parsed)
        {
            parsed = default;
            int colon = side.IndexOf(':');
            if (colon <= 0 || colon == side.Length - 1) return false;
            parsed = (new string(side[..colon]), new string(side[(colon + 1)..]));
            return true;
        }
    }

    public sealed record GoldenAttr(string AttrType, string Value, string WonBy);

    /// <summary>Explain sink for the golden-NAME survivorship decision (case-browser cluster view).
    /// Filled only when requested; selection logic is identical either way.</summary>
    public sealed class NameSurvivalExplain
    {
        public string? Anchor;
        public int AnchorCount;
        /// <summary>Every spelling longer than the anchor, with its verdict: did the given name
        /// align, and which shorter member spelling witnessed the chain extension (the bridge).</summary>
        public List<(string Name, int Count, bool GivenAligns, string? Bridge)> Extensions = [];
        public string? Chosen; // null = anchor survived as-is
    }

    /// <summary>
    /// Survivorship for one cluster — the single source of truth used by BOTH the merge-CSV emit
    /// and the case browser's cluster view.
    ///
    /// Golden name (2026-06-12): Arabic names in this domain are a CHAIN (given + father + grandfather
    /// [+ family]) and each source captures a different slice — dealers often record only
    /// given+father, occasionally given+grandfather Western-style ("first+last"). "Most
    /// frequent wins" therefore survived the SHORTER form in 199 identities where a fuller
    /// chain was present among members ('Adel Sabr' ×3 beat 'Adil Saber Kareem';
    /// probes_enrichment.sql measures the gap). Anchor on the most-attested spelling, then
    /// survive the LONGEST member name that continues the same chain. A fuller chain qualifies
    /// when it (a) preserves the anchor's GIVEN name (first token) and (b) extends ANY shorter
    /// member spelling as an ordered fuzzy token subsequence — leaning on the cluster's own
    /// transitivity, the same mechanism that merged it: anchor 'adel sabr' cannot reach
    /// 'adil saber kareem' directly (middle tokens too far apart), but member 'adel saber'
    /// bridges exactly — and 'adil kareem' (given+grandfather, the Western "first+last"
    /// entry style) bridges by skipping the father token, which the subsequence walk allows.
    /// Order-preserving on purpose: 'ali mohammed' must NOT extend to 'mohammed ali kamil'
    /// — name-order inversion is father/son evidence, not a chain slice (those stay for
    /// the steward's enrich/compose action, Phase 5).
    ///
    /// <para>How the chosen chain is SHOWN is <paramref name="nameOptions"/>' business (null = the defaults: the
    /// title-cased match form). With <see cref="GoldenNameOptions.DisplayFromRecordNames"/> on, the
    /// <c>full_name</c> value is the chain as one of its records wrote it (<see cref="GoldenDisplayName"/>);
    /// the choice of chain, its <c>WonBy</c> reason and every other attribute are the same either way. The
    /// options' chain rules (<see cref="GoldenNameOptions.PlaceholderNames"/>, <see cref="GoldenNameOptions.PlaceholderTokens"/>,
    /// <see cref="GoldenNameOptions.MinimumLetters"/>, <see cref="GoldenNameOptions.PresentableOnly"/>; all off by
    /// default) take the chains they refuse out of the choice first; with none left there is no <c>full_name</c>.</para>
    /// </summary>
    public static List<GoldenAttr> SurviveGolden(List<RealRecord> members, NameSurvivalExplain? explain = null, GoldenNameOptions? nameOptions = null)
    {
        var golden = new List<GoldenAttr>();

        var names = members.Where(m => m.NormName.Length > 0).Select(m => m.NormName).ToList();
        if (nameOptions is { FiltersChains: true } && names.Count > 0)
        {
            // Chains the options refuse never stand as the shown name (GoldenNameOptions.MayShow); the best of
            // the others is chosen exactly as before, and a golden with none left shows no name.
            var verdicts = new Dictionary<string, bool>(StringComparer.Ordinal);
            names = names.Where(n => verdicts.TryGetValue(n, out var ok) ? ok : verdicts[n] = nameOptions.MayShow(n, members)).ToList();
        }
        if (names.Count > 0)
        {
            var groups = names.GroupBy(x => x)
                .Select(g => (Name: g.Key, Count: g.Count(), Tokens: g.Key.Split(' ', StringSplitOptions.RemoveEmptyEntries)))
                .OrderByDescending(g => g.Count).ThenByDescending(g => g.Name.Length)
                .ThenBy(g => g.Name, StringComparer.Ordinal).ToList();
            var anchor = groups[0];
            var fullest = groups
                .Where(g => g.Tokens.Length > anchor.Tokens.Length
                         && RealMatcher.TokensAlign(anchor.Tokens[0], g.Tokens[0])
                         && groups.Any(m => m.Tokens.Length < g.Tokens.Length && IsChainExtension(m.Tokens, g.Tokens)))
                .OrderByDescending(g => g.Tokens.Length).ThenByDescending(g => g.Count)
                .ThenByDescending(g => g.Name.Length).ThenBy(g => g.Name, StringComparer.Ordinal)
                .ToList();
            if (explain is not null)
            {
                explain.Anchor = anchor.Name;
                explain.AnchorCount = anchor.Count;
                foreach (var g in groups.Where(g => g.Tokens.Length > anchor.Tokens.Length))
                {
                    bool givenAligns = RealMatcher.TokensAlign(anchor.Tokens[0], g.Tokens[0]);
                    string? bridge = givenAligns
                        ? groups.Where(m => m.Tokens.Length < g.Tokens.Length && IsChainExtension(m.Tokens, g.Tokens))
                                .Select(m => m.Name).FirstOrDefault()
                        : null;
                    explain.Extensions.Add((g.Name, g.Count, givenAligns, bridge));
                }
                explain.Chosen = fullest.Count > 0 ? fullest[0].Name : null;
            }
            string chosen = fullest.Count > 0 ? fullest[0].Name : anchor.Name;
            string shown = nameOptions is { DisplayFromRecordNames: true }
                ? GoldenDisplayName.Choose(members, chosen, nameOptions) ?? TitleCaseForDisplay(chosen)
                : TitleCaseForDisplay(chosen);
            golden.Add(new GoldenAttr("full_name", shown, fullest.Count > 0 ? "longest-chain" : "confidence-recency"));
        }
        // Golden city: most-frequent normalized city (display/probe value; spelling variants of
        // one city count separately — fuzzy city unification is a Phase 4/steward concern).
        var cities = members.Where(m => m.NormCity.Length > 0).Select(m => m.NormCity).ToList();
        if (cities.Count > 0)
        {
            var bestCity = cities.GroupBy(x => x).OrderByDescending(g => g.Count())
                                 .ThenBy(g => g.Key, StringComparer.Ordinal).First().Key;
            golden.Add(new GoldenAttr("city", TitleCaseForDisplay(bestCity), "confidence-recency"));
        }
        // Golden phone: most-frequent normalized strong phone; fall back to the cluster's weak
        // (9-digit truncated-form) phone when no strong one exists, so weak-only clusters still
        // surface a contact number instead of a blank (946 such clusters before this fix).
        var phones = members.SelectMany(m => m.Phones).ToList();
        string phoneWonBy = "confidence-recency";
        if (phones.Count == 0) { phones = members.SelectMany(m => m.WeakPhones).ToList(); phoneWonBy = "weak-fallback"; }
        if (phones.Count > 0)
        {
            var best = phones.GroupBy(x => x).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).First().Key;
            golden.Add(new GoldenAttr("phone", best, phoneWonBy));
        }
        // Golden national id: rare, strong. Most-frequent wins, ties broken ordinally — must NOT be
        // member-order dependent (CSV row order carries no contract; registry hashing needs stability).
        var id = members.Select(m => m.NationalId).Where(x => x is not null)
            .GroupBy(x => x!).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
            .FirstOrDefault()?.Key;
        if (id is not null) golden.Add(new GoldenAttr("national_id", id, "source-priority"));

        // Golden e-mail: same most-frequent/ordinal discipline. Only sources that carry e-mail
        // contribute, so pre-existing clusters emit nothing and their canonicals stay unchanged.
        var email = members.SelectMany(m => m.Emails ?? [])
            .GroupBy(x => x).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
            .FirstOrDefault()?.Key;
        if (email is not null) golden.Add(new GoldenAttr("email", email, "confidence-recency"));

        return golden;
    }

    /// <summary>The <c>WonBy</c> of a value a person set (<see cref="StewardOverrides"/>).</summary>
    public const string WonByOverride = "steward-override";

    /// <summary>
    /// Put a customer's sticky overrides over its survived values: an overridden attribute carries the
    /// override's value (added when survivorship had none), with <see cref="WonByOverride"/>; every other
    /// attribute is untouched. No overrides: the same list back.
    /// </summary>
    public static List<GoldenAttr> ApplyOverrides(List<GoldenAttr> survived, IReadOnlyList<(string Attr, string Value)> overrides)
    {
        if (overrides.Count == 0) return survived;
        var result = new List<GoldenAttr>(survived.Count + overrides.Count);
        foreach (var g in survived)
            if (!overrides.Any(o => o.Attr == g.AttrType)) result.Add(g);
        foreach (var (attr, value) in overrides) result.Add(new GoldenAttr(attr, value, WonByOverride));
        return result;
    }

    /// <summary>Display casing for golden name/city: the survived value is match-normalized
    /// (lowercased); title-case it for presentation ("sample person" → "Sample Person"). Deterministic
    /// (InvariantCulture) so the golden payload hash stays stable across runs. Matching is
    /// unaffected — the matcher reads each source record's NormName, never the golden's stored name.</summary>
    private static string TitleCaseForDisplay(string s) =>
        System.Globalization.CultureInfo.InvariantCulture.TextInfo.ToTitleCase(s);

    /// <summary>shorter is an ordered subsequence of longer under fuzzy token alignment
    /// (exact / containment / Jaro-Winkler / consonant-skeleton — RealMatcher.TokensAlign), so
    /// 'adel sabr' extends to 'adil saber kareem' and 'adil kareem' (given+grandfather)
    /// extends to the same chain by skipping the father token.</summary>
    private static bool IsChainExtension(string[] shorter, string[] longer)
    {
        int j = 0;
        foreach (var tok in shorter)
        {
            while (j < longer.Length && !RealMatcher.TokensAlign(tok, longer[j])) j++;
            if (j >= longer.Length) return false;
            j++;
        }
        return true;
    }
}
