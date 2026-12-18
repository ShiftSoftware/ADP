namespace ShiftSoftware.ADP.Hawta;

/// <summary>
/// The hours of the day in which the rows of a source hardly ever change, so it is read less often
/// (<see cref="SnapshotSource.QuietHours"/>). Local times of one time zone; the end may be on the next day.
///
/// <para>The quiet interval begins to count with the first good read inside these hours. So every source is read
/// once more after they begin, and the last changes of the day still arrive soon. The next read is never due later
/// than the end of the hours. After a start of the agent every source is due at once, also in these hours.</para>
/// </summary>
public sealed class SnapshotQuietHours
{
    private readonly TimeZoneInfo timeZone;

    /// <param name="timeZoneId">The time zone, for example <c>Europe/Berlin</c>. An unknown one throws here, so the host does not start with it.</param>
    /// <param name="start">The first moment of the quiet hours.</param>
    /// <param name="end">The first moment after them: a read that starts exactly then is one of the day. Earlier than <paramref name="start"/>: on the next day.</param>
    /// <param name="interval">The time between two reads in the quiet hours. Null: no reads until they end.</param>
    /// <param name="retryFor">How long after the start a failed read is still tried again at the normal interval. Later it counts like a good one. One hour when null.</param>
    public SnapshotQuietHours(string timeZoneId, TimeOnly start, TimeOnly end, TimeSpan? interval, TimeSpan? retryFor = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(timeZoneId);
        if (start == end)
            throw new ArgumentException("Quiet hours need an end that is not their start.", nameof(end));
        if (interval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(interval), interval, "The interval of quiet hours must be positive, or null for no reads.");
        if (retryFor < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(retryFor), retryFor, "The time for tries after a failed read cannot be negative.");

        timeZone = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        Start = start;
        End = end;
        Interval = interval;
        RetryFor = retryFor ?? TimeSpan.FromHours(1);
    }

    public string TimeZoneId => timeZone.Id;
    public TimeOnly Start { get; }
    public TimeOnly End { get; }
    public TimeSpan? Interval { get; }
    public TimeSpan RetryFor { get; }

    /// <summary>When a source is due again, after a read that started at <paramref name="readStartedAt"/> and is merged now.</summary>
    /// <param name="cadence">The source's normal interval.</param>
    /// <param name="good">Whether the read arrived, also when it brought nothing new.</param>
    internal DateTimeOffset NextDue(TimeSpan cadence, DateTimeOffset readStartedAt, bool good, DateTimeOffset now)
    {
        if (HoursAround(readStartedAt) is not { } quiet
            || (!good && readStartedAt < quiet.Start + RetryFor))
        {
            return now + cadence;
        }

        // Already past when the read ran over the end. Then the first read of the day is due at once.
        return Interval is { } interval && now + interval < quiet.End ? now + interval : quiet.End;
    }

    private (DateTimeOffset Start, DateTimeOffset End)? HoursAround(DateTimeOffset moment)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(moment, timeZone).DateTime);
        foreach (var date in new[] { today, today.AddDays(-1) })
        {
            var start = At(date, Start);
            var end = At(End > Start ? date : date.AddDays(1), End);
            if (start <= moment && moment < end)
                return (start, end);
        }

        return null;
    }

    private DateTimeOffset At(DateOnly date, TimeOnly time)
    {
        // When the clock is set forward, some local times do not exist: the next one that does counts.
        // When it is set back, some exist twice: the first one counts.
        var local = date.ToDateTime(time);
        while (timeZone.IsInvalidTime(local))
            local = local.AddMinutes(1);

        return new DateTimeOffset(local, timeZone.IsAmbiguousTime(local)
            ? timeZone.GetAmbiguousTimeOffsets(local).Max()
            : timeZone.GetUtcOffset(local));
    }
}
