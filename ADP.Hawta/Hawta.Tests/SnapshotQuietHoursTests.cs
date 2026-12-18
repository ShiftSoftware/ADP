using Xunit;

namespace ShiftSoftware.ADP.Hawta.Tests;

/// <summary>When a source with quiet hours is due again. Times are written as local times of the zone.</summary>
public sealed class SnapshotQuietHoursTests
{
    private static readonly TimeSpan Cadence = TimeSpan.FromMinutes(15);

    /// <summary>22:00 to 08:00 at UTC+5 all year, one read every 2 hours.</summary>
    private static readonly SnapshotQuietHours Night = new("Indian/Maldives", new(22, 0), new(8, 0), TimeSpan.FromHours(2));

    private static DateTimeOffset Local(string time, int utcOffset = 5) =>
        new(DateTime.ParseExact(time, "yyyy-MM-dd HH:mm", null), TimeSpan.FromHours(utcOffset));

    [Theory]
    // The start belongs to the quiet hours, the minute before it does not.
    [InlineData("2026-12-17 21:59", "2026-12-17 22:00", true, "2026-12-17 22:15")]
    [InlineData("2026-12-17 22:00", "2026-12-17 22:01", true, "2026-12-18 00:01")]
    [InlineData("2026-12-17 22:01", "2026-12-17 22:02", true, "2026-12-18 00:02")]
    // A read that began before them and ended inside is followed by one more.
    [InlineData("2026-12-17 21:50", "2026-12-17 22:10", true, "2026-12-17 22:25")]
    // After midnight they are still the hours of the day before.
    [InlineData("2026-12-18 00:00", "2026-12-18 00:05", true, "2026-12-18 02:05")]
    [InlineData("2026-12-18 05:30", "2026-12-18 05:31", true, "2026-12-18 07:31")]
    // Never later than their end, which is a moment of the day.
    [InlineData("2026-12-18 06:00", "2026-12-18 06:01", true, "2026-12-18 08:00")]
    [InlineData("2026-12-18 07:59", "2026-12-18 08:10", true, "2026-12-18 08:00")]
    [InlineData("2026-12-18 08:00", "2026-12-18 08:01", true, "2026-12-18 08:16")]
    [InlineData("2026-12-18 08:01", "2026-12-18 08:02", true, "2026-12-18 08:17")]
    // A failed read is tried again soon for an hour. Then it counts like a good one.
    [InlineData("2026-12-17 21:58", "2026-12-17 22:08", false, "2026-12-17 22:23")]
    [InlineData("2026-12-17 22:05", "2026-12-17 22:06", false, "2026-12-17 22:21")]
    [InlineData("2026-12-17 22:59", "2026-12-17 23:09", false, "2026-12-17 23:24")]
    [InlineData("2026-12-17 23:00", "2026-12-17 23:10", false, "2026-12-18 01:10")]
    [InlineData("2026-12-18 03:00", "2026-12-18 03:10", false, "2026-12-18 05:10")]
    public void TheNextReadIsDue(string startedAt, string now, bool good, string due) =>
        Assert.Equal(Local(due), Night.NextDue(Cadence, Local(startedAt), good, Local(now)));

    [Fact]
    public void ASourceThatNeverAnswersAtNight_IsTriedAFewTimes_AndAgainInTheMorning()
    {
        var reads = new List<string>();
        var due = Local("2026-12-17 21:55");
        while (due <= Local("2026-12-18 08:30"))
        {
            reads.Add(due.ToString("HH:mm"));
            due = Night.NextDue(Cadence, due, good: false, now: due + TimeSpan.FromMinutes(1));
        }

        Assert.Equal(
            ["21:55", "22:11", "22:27", "22:43", "22:59", "23:15", "01:16", "03:17", "05:18", "07:19", "08:00", "08:16"], reads);
    }

    [Fact]
    public void WithoutAnInterval_TheNextReadIsAtTheEnd()
    {
        var silent = new SnapshotQuietHours("Indian/Maldives", new(22, 0), new(8, 0), interval: null);
        Assert.Equal(Local("2026-12-18 08:00"),
            silent.NextDue(Cadence, Local("2026-12-17 22:20"), good: true, Local("2026-12-17 22:21")));
        Assert.Equal(Local("2026-12-17 22:36"),
            silent.NextDue(Cadence, Local("2026-12-17 22:20"), good: false, Local("2026-12-17 22:21")));
    }

    [Fact]
    public void AnIntervalShorterThanTheNormalOne_CountsToo_AndHoursWithinOneDay()
    {
        var noon = new SnapshotQuietHours("Indian/Maldives", new(12, 0), new(13, 0), TimeSpan.FromMinutes(5));
        Assert.Equal(Local("2026-12-17 12:06"),
            noon.NextDue(Cadence, Local("2026-12-17 12:00"), good: true, Local("2026-12-17 12:01")));
        Assert.Equal(Local("2026-12-17 13:15"),
            noon.NextDue(Cadence, Local("2026-12-17 13:00"), good: true, Local("2026-12-17 13:00")));
    }

    [Fact]
    public void WhenTheClockChanges_TheEdgesFollowTheLocalTime()
    {
        // Berlin, 29 March 2026: 02:00 becomes 03:00. The night has 9 hours, and 08:00 is at UTC+2.
        var night = new SnapshotQuietHours("Europe/Berlin", new(22, 0), new(8, 0), interval: null);
        Assert.Equal(Local("2026-03-29 08:00", 2),
            night.NextDue(Cadence, Local("2026-03-28 23:00", 1), good: true, Local("2026-03-28 23:01", 1)));

        // An end at 02:30 does not exist that night: 03:00 counts.
        var early = new SnapshotQuietHours("Europe/Berlin", new(22, 0), new(2, 30), interval: null);
        Assert.Equal(Local("2026-03-29 03:00", 2),
            early.NextDue(Cadence, Local("2026-03-29 01:30", 1), good: true, Local("2026-03-29 01:31", 1)));

        // 25 October 2026: 02:30 comes twice, and the first one counts.
        Assert.Equal(Local("2026-10-25 02:30", 2),
            early.NextDue(Cadence, Local("2026-10-25 01:30", 2), good: true, Local("2026-10-25 01:31", 2)));
    }

    [Fact]
    public void WrongSettings_AreRefusedAtTheStart()
    {
        Assert.Throws<TimeZoneNotFoundException>(() => new SnapshotQuietHours("Asia/Nowhere", new(22, 0), new(8, 0), null));
        Assert.Throws<ArgumentException>(() => new SnapshotQuietHours("Indian/Maldives", new(22, 0), new(22, 0), null));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new SnapshotQuietHours("Indian/Maldives", new(22, 0), new(8, 0), TimeSpan.Zero));
    }
}
