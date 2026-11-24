using ShiftSoftware.ADP.WarrantyClaims.Data.Services;
using Xunit;

namespace ShiftSoftware.ADP.WarrantyClaims.Data.Tests;

/// <summary>When a claim the dealer typed in by hand is for the same repair as a DMS work order.</summary>
public class DmsWorkOrderClaimMatchTests
{
    private static readonly DateTime Opened = new(2026, 11, 10, 9, 0, 0);
    private static readonly DateTime Closed = new(2026, 11, 12, 17, 0, 0);

    [Theory]
    [InlineData("SDU00000491")]
    [InlineData("sdu00000491")]
    [InlineData(" SDU 00000491 ")]
    public void The_work_order_number_as_repair_order_number_is_the_same_repair_whatever_the_date(string claimRepairOrderNo)
    {
        Assert.True(DmsWorkOrderClaimMatch.IsSameRepair(claimRepairOrderNo, new DateTime(2025, 1, 1), "SDU00000491", Opened, Closed));
    }

    [Theory]
    [InlineData(2026, 11, 7)]
    [InlineData(2026, 11, 11)]
    [InlineData(2026, 11, 15)]
    public void A_repair_date_within_three_days_of_the_open_period_is_the_same_repair(int year, int month, int day)
    {
        Assert.True(DmsWorkOrderClaimMatch.IsSameRepair("RO-TYPED", new DateTime(year, month, day), "SDU00000491", Opened, Closed));
    }

    [Theory]
    [InlineData(2026, 11, 6)]
    [InlineData(2026, 11, 16)]
    public void A_repair_date_further_away_with_another_number_is_another_repair(int year, int month, int day)
    {
        Assert.False(DmsWorkOrderClaimMatch.IsSameRepair("RO-TYPED", new DateTime(year, month, day), "SDU00000491", Opened, Closed));
    }

    [Fact]
    public void Only_one_work_order_date_is_enough()
    {
        Assert.True(DmsWorkOrderClaimMatch.IsSameRepair(null, new DateTime(2026, 11, 14), "X", workOrderOpened: null, workOrderClosed: Closed));
        Assert.True(DmsWorkOrderClaimMatch.IsSameRepair(null, new DateTime(2026, 11, 8), "X", workOrderOpened: Opened, workOrderClosed: null));
    }

    [Fact]
    public void Without_a_matching_number_or_any_dates_it_is_not_the_same_repair()
    {
        Assert.False(DmsWorkOrderClaimMatch.IsSameRepair("", null, "", Opened, Closed));
        Assert.False(DmsWorkOrderClaimMatch.IsSameRepair(null, new DateTime(2026, 11, 11), "SDU1", null, null));
    }
}
