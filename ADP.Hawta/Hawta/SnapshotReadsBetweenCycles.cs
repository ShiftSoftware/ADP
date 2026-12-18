namespace ShiftSoftware.ADP.Hawta;

/// <summary>
/// The reads of sources with <see cref="SnapshotSource.ReadBetweenCycles"/>. Each runs on a thread of its own and only
/// fills memory; a later cycle of the loop merges what it brought. Only the loop's thread calls this class, so its list
/// needs no lock: the thread of a read sets nothing here but its result and its row count.
///
/// <para>A read that ends starts no other read, because the process may not hold the write gate at that moment. A
/// read that is cancelled keeps its place in the limits until its thread has really ended, because until then the
/// remote box still works for it.</para>
/// </summary>
internal sealed class SnapshotReadsBetweenCycles(SnapshotAgentOptions options)
{
    private readonly List<Read> reads = [];

    /// <summary>Threads of reads that still run, the cancelled ones included.</summary>
    public int Running => reads.Count(read => !read.Thread.IsCompleted);

    /// <summary>Rows in memory, of reads that run or wait for their merge.</summary>
    public long BufferedRows => reads.Sum(read => Interlocked.Read(ref read.Rows));

    /// <summary>Whether a read of this source runs, waits for its merge, or was cancelled and has not ended yet.</summary>
    public bool Holds(SnapshotSource source) => reads.Any(read => read.Source == source);

    /// <summary>Whether a cycle can take a result of this source now: rows, or why there are none.</summary>
    public bool HasEnded(SnapshotSource source) => reads.Any(read => read.Source == source && read.CanBeTaken);

    /// <summary>The places of each concurrency group that running threads hold.</summary>
    public IReadOnlyDictionary<string, int> GroupPlaces() => reads
        .Where(read => !read.Thread.IsCompleted && read.Source.ConcurrencyGroup is not null)
        .GroupBy(read => read.Source.ConcurrencyGroup!, StringComparer.OrdinalIgnoreCase)
        .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Starts reads of these sources while there are places: <see cref="SnapshotAgentOptions.IngestDegree"/> in all,
    /// <see cref="SnapshotAgentOptions.IngestMaxPerConcurrencyGroup"/> per group, and none while
    /// <see cref="SnapshotAgentOptions.IngestMaxBufferedRows"/> rows are in memory. The first in the list starts first.
    /// </summary>
    public void Start(IEnumerable<SnapshotSource> dueFirstToLast)
    {
        var groups = GroupPlaces().ToDictionary(StringComparer.OrdinalIgnoreCase);
        foreach (var source in dueFirstToLast)
        {
            if (Running >= options.IngestDegree || BufferedRows >= options.IngestMaxBufferedRows)
                return;

            var group = source.ConcurrencyGroup;
            if (Holds(source) || (group is not null && groups.GetValueOrDefault(group) >= options.IngestMaxPerConcurrencyGroup))
                continue;

            Begin(source);
            if (group is not null)
                groups[group] = groups.GetValueOrDefault(group) + 1;
        }
    }

    private void Begin(SnapshotSource source)
    {
        var read = new Read(source, DateTime.UtcNow, options.TimeProvider.GetUtcNow());
        try
        {
            read.Thread = Task.Factory.StartNew(
                () => SnapshotFetched.Run(
                    source, options.TimeProvider, rows => Interlocked.Add(ref read.Rows, rows), read.Cancellation.Token),
                CancellationToken.None,
                TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach,
                TaskScheduler.Default);
        }
        catch (Exception exception)
        {
            // The thread itself could not be made. The read ends at once, as failed.
            read.Thread = Task.FromResult(new SnapshotFetched(null, exception, TimeSpan.Zero, 0, read.StartedAt, read.AskedAt));
        }

        reads.Add(read);
    }

    /// <summary>
    /// Takes the results of these sources for a cycle to merge: their rows, or why there are none. A taken read leaves
    /// the list, unless its thread still runs after a cancel; then it keeps its place until it ends.
    /// </summary>
    public Dictionary<string, SnapshotFetched> Take(IEnumerable<SnapshotSource> sources)
    {
        var wanted = sources.ToHashSet();
        var taken = new Dictionary<string, SnapshotFetched>(StringComparer.OrdinalIgnoreCase);
        foreach (var read in reads.Where(read => read.CanBeTaken && wanted.Contains(read.Source)).ToList())
        {
            taken[read.Source.Key] = read.Overdue ?? read.Thread.Result;
            read.Taken = true;
            if (read.Thread.IsCompleted)
                reads.Remove(read);
        }

        return taken;
    }

    /// <summary>
    /// Cancels the reads that run longer than <see cref="SnapshotAgentOptions.ReadTimeLimit"/>. Each can be taken at once
    /// as failed, and keeps its place until its thread ends.
    /// </summary>
    public void CancelTheOverdue()
    {
        var now = options.TimeProvider.GetUtcNow();
        foreach (var read in reads.Where(read => read is { Overdue: null, Taken: false, GivenUpAt: null } && !read.Thread.IsCompleted))
        {
            var elapsed = now - read.AskedAt;
            if (elapsed < options.ReadTimeLimit)
                continue;

            read.Overdue = new SnapshotFetched(
                null,
                new TimeoutException(
                    $"The read took longer than {options.ReadTimeLimit.TotalMinutes:0.##} minutes in all, so it was cancelled."),
                elapsed, 0, read.StartedAt, read.AskedAt, SnapshotFetchOutcome.Cancelled);
            GiveUp(read, now);
        }
    }

    /// <summary>
    /// Cancels every read and gives its result up: rows of a read that ended are not merged either. Returns what each
    /// gave up, for <c>meta.FetchRuns</c>, with this outcome. A read that had failed by itself keeps the outcome
    /// <see cref="SnapshotFetchOutcome.Failed"/> and its error. Reads that were given up before are not in it again.
    /// </summary>
    public IReadOnlyList<(SnapshotSource Source, SnapshotFetched Fetched)> GiveUpAll(string outcome)
    {
        var now = options.TimeProvider.GetUtcNow();
        var givenUp = new List<(SnapshotSource, SnapshotFetched)>();
        foreach (var read in reads.ToList())
        {
            if (read.GivenUpAt is null || read.CanBeTaken)
            {
                var ended = read.Thread.IsCompleted && read.Overdue is null ? read.Thread.Result : null;
                var failedByItself = ended?.Failure is { } failure and not OperationCanceledException;
                givenUp.Add((read.Source, new SnapshotFetched(
                    null, ended?.Failure, ended?.Elapsed ?? now - read.AskedAt, ended?.AccountedRows ?? 0, read.StartedAt,
                    read.AskedAt, read.Overdue?.Outcome ?? (failedByItself ? SnapshotFetchOutcome.Failed : outcome))));
            }

            read.Taken = true;
            GiveUp(read, now);
            if (read.Thread.IsCompleted)
                reads.Remove(read);
        }

        return givenUp;
    }

    /// <summary>Removes the cancelled reads whose threads have ended, so their places are free again.</summary>
    public void Sweep() => reads.RemoveAll(read => read.Taken && read.Thread.IsCompleted);

    /// <summary>The cancelled reads that still run this long after the cancel. Each is named once.</summary>
    public IReadOnlyList<SnapshotSource> StillRunningAfterCancel(TimeSpan after)
    {
        var now = options.TimeProvider.GetUtcNow();
        var stuck = reads
            .Where(read => read is { GivenUpAt: not null, Warned: false } && !read.Thread.IsCompleted && now - read.GivenUpAt >= after)
            .ToList();
        foreach (var read in stuck)
            read.Warned = true;
        return [.. stuck.Select(read => read.Source)];
    }

    /// <summary>A task that ends when any read ends. Null when there is none to wait for.</summary>
    public Task? AnyEnds() => reads.Count == 0 ? null : Task.WhenAny(reads.Select(read => (Task)read.Thread));

    /// <summary>Waits until every thread has ended, at most this long. Threads that are still running then are left alone.</summary>
    public async Task WaitForTheThreadsAsync(TimeSpan atMost)
    {
        var running = reads.Select(read => (Task)read.Thread).Where(thread => !thread.IsCompleted).ToList();
        if (running.Count > 0)
            await Task.WhenAny(Task.WhenAll(running), Task.Delay(atMost));
        Sweep();
    }

    private static void GiveUp(Read read, DateTimeOffset now)
    {
        read.GivenUpAt ??= now;
        try
        {
            // A source's cancel callback may wait for its driver, so it never runs on the loop's thread.
            _ = Task.Run(read.Cancellation.Cancel);
        }
        catch
        {
            // The thread ends by itself then, at the latest at the command timeout of its source.
        }
    }

    private sealed class Read(SnapshotSource source, DateTime startedAt, DateTimeOffset askedAt)
    {
        public SnapshotSource Source { get; } = source;
        public DateTime StartedAt { get; } = startedAt;
        public DateTimeOffset AskedAt { get; } = askedAt;
        public CancellationTokenSource Cancellation { get; } = new();
        public Task<SnapshotFetched> Thread { get; set; } = null!;

        /// <summary>Rows in memory. Changed by the read's thread.</summary>
        public long Rows;

        /// <summary>The failure of a read that took too long. It can be taken before the thread ends.</summary>
        public SnapshotFetched? Overdue { get; set; }

        public bool Taken { get; set; }
        public DateTimeOffset? GivenUpAt { get; set; }
        public bool Warned { get; set; }

        public bool CanBeTaken => !Taken && (Overdue is not null || (GivenUpAt is null && Thread.IsCompleted));
    }
}
