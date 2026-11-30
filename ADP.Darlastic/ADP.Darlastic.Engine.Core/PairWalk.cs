using System.Runtime.ExceptionServices;

namespace ShiftSoftware.ADP.Darlastic.Engine;

/// <summary>
/// How the pair walk of <see cref="Merge.ClusterFromBlocks"/> uses the machine. It never changes a result: every
/// degree scores the same pairs and hands them on in the same order, so clusters, edges, queue, catalogue and counts
/// are the same. That is why it is not part of <see cref="MatchSettings"/> and is not recorded with a run.
/// </summary>
public sealed record PairWalkOptions
{
    /// <summary>Every core of the machine.</summary>
    public static PairWalkOptions Default { get; } = new();

    /// <summary>
    /// The most threads that score candidate pairs at once, the calling thread included. Defaults to
    /// <see cref="Environment.ProcessorCount"/>; 1 scores on the calling thread alone. Below 1 is refused. The threads
    /// besides the caller run below normal priority.
    /// </summary>
    public int MaxDegreeOfParallelism { get; init; } = Environment.ProcessorCount;

    /// <summary>Unique pairs scored per stage, 28 bytes each (117 MB at the default).</summary>
    internal int StagePairs { get; init; } = 1 << 22;

    /// <summary>Pairs a scoring thread takes at a time.</summary>
    internal int Grain { get; init; } = 2048;
}

/// <summary>
/// The pair keys the walk has met: open addressing with linear probing and a multiplicative hash, in one array sized
/// from the most keys it will be given (the walk's candidate slots), so it is never more than half full. A key is
/// <c>(a &lt;&lt; 32) | b</c> with <c>a &lt; b</c>, so never 0, which marks a free slot. (A <see cref="HashSet{T}"/>
/// of these keys is slow: a <see cref="long"/> hashes to its two halves XORed, and both are small record indices.)
/// More keys than a table can take for that load go to a <see cref="HashSet{T}"/>.
/// </summary>
internal sealed class PairSet
{
    /// <summary>The most keys a table is sized for: two slots a key, up to 2^30 slots.</summary>
    public const long MaxTableKeys = 1L << 29;

    private readonly long[]? table;
    private readonly HashSet<long>? overflow;
    private readonly int shift, mask;
    private int count;

    public PairSet(long maxKeys, long maxTableKeys = MaxTableKeys)
    {
        if (maxKeys > maxTableKeys)
        {
            overflow = [];
            return;
        }
        int bits = 1;
        while ((1L << bits) < 2 * maxKeys) bits++;
        table = new long[1 << bits];
        shift = 64 - bits;
        mask = (1 << bits) - 1;
    }

    /// <summary>Slots in the table; 0 when the keys go to a <see cref="HashSet{T}"/>.</summary>
    public int Capacity => table?.Length ?? 0;

    /// <summary>True the first time <paramref name="key"/> is added.</summary>
    public bool Add(long key)
    {
        if (table is null) return overflow!.Add(key);
        int i = (int)((ulong)key * 0x9E3779B97F4A7C15UL >> shift);
        while (true)
        {
            long v = table[i];
            if (v == key) return false;
            if (v == 0)
            {
                // A full table would never find a free slot again.
                if (count == mask) throw new InvalidOperationException("More pair keys than the set was sized for.");
                table[i] = key;
                count++;
                return true;
            }
            i = (i + 1) & mask;
        }
    }
}

/// <summary>
/// One stage of the pair walk: unique candidate pairs in walk order, then the score, flags and categories of each at
/// its own index. Scoring is a pure function of the two records and the match settings, so which thread scored a pair,
/// and when, cannot show in the result.
/// </summary>
internal sealed class PairStage(int capacity)
{
    public readonly long[] Pairs = new long[capacity];
    public readonly double[] Scores = new double[capacity];
    public readonly MatchFlags[] PairFlags = new MatchFlags[capacity];
    public readonly CaseCat[] Categories = new CaseCat[capacity];
    public int Count;

    /// <summary>Append a pair; true when the stage is full.</summary>
    public bool Add(long pair)
    {
        Pairs[Count++] = pair;
        return Count == Pairs.Length;
    }

    /// <summary>
    /// Score and categorise the stage on up to <paramref name="degree"/> threads, the calling thread included. Each
    /// thread opens <paramref name="settings"/> itself rather than rely on the caller's scope reaching it. A failure
    /// is rethrown here, once every thread has stopped: the one of the earliest pair, which one thread would have met
    /// first.
    /// </summary>
    public void Score(IReadOnlyList<RealRecord> records, MatchSettings settings, int degree, int grain)
    {
        int count = Count, next = 0, failedAt = int.MaxValue;
        if (count == 0) return;
        Exception? failure = null;
        var gate = new object();

        void Work()
        {
            int k = -1;
            try
            {
                using var scope = settings.Use();
                while (true)
                {
                    int from = Interlocked.Add(ref next, grain) - grain;
                    if (from >= count || from >= Volatile.Read(ref failedAt)) return;
                    int to = from + Math.Min(grain, count - from);
                    for (k = from; k < to; k++)
                    {
                        long pair = Pairs[k];
                        var a = records[(int)(pair >> 32)];
                        var b = records[(int)(uint)pair];
                        double s = RealMatcher.Score(a, b, out var flags);
                        Scores[k] = s;
                        PairFlags[k] = flags;
                        Categories[k] = CaseCategories.Categorize(a, b, s, flags);
                    }
                }
            }
            catch (Exception ex)
            {
                lock (gate)
                    if (k < failedAt)
                    {
                        failure = ex;
                        Volatile.Write(ref failedAt, k);
                    }
            }
        }

        // Threads of the walk's own, started per stage: the host's thread pool is not borrowed. Below normal priority,
        // so a web app that runs the resolve in its own process still answers requests first; the calling thread
        // keeps taking grains meanwhile.
        int workers = (int)Math.Min(degree, ((long)count + grain - 1) / grain);
        var threads = new Thread[Math.Max(0, workers - 1)];
        for (int t = 0; t < threads.Length; t++)
        {
            threads[t] = new Thread(Work) { IsBackground = true, Name = "Darlastic pair walk", Priority = ThreadPriority.BelowNormal };
            threads[t].Start();
        }
        Work();
        foreach (var thread in threads) thread.Join();
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
