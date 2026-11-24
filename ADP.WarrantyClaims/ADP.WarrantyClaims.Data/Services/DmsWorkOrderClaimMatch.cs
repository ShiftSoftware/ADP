using Microsoft.EntityFrameworkCore;
using ShiftSoftware.ADP.WarrantyClaims.Data.Entities;
using ShiftSoftware.ADP.WarrantyClaims.Shared.Enums;

namespace ShiftSoftware.ADP.WarrantyClaims.Data.Services;

/// <summary>
/// Finds a claim a dealer typed in by hand for the same repair as a DMS work order, so the system does not draft a
/// second claim for it. Manual claims carry no link to the work order, so the match is by what they share: the same
/// company and VIN, and either the work order number as the repair order number or a repair date close to the work
/// order's dates.
/// </summary>
public static class DmsWorkOrderClaimMatch
{
    /// <summary>How far a manual claim's repair date may be from the work order's dates and still be the same repair.</summary>
    public static readonly TimeSpan RepairDateTolerance = TimeSpan.FromDays(3);

    /// <summary>
    /// The live (not deleted) manual claim of <paramref name="companyID"/> for this repair, if any.
    /// <paramref name="claims"/> is the claim set without data-level access or global filters.
    /// </summary>
    public static async Task<WarrantyClaim?> FindManualClaimAsync(
        IQueryable<WarrantyClaim> claims, long companyID, string vin, string? repairOrderNo, DateTime? repairDate, DateTime? repairCompletionDate)
    {
        vin = (vin ?? "").Trim().ToUpperInvariant();

        // A VIN has a handful of claims at most, so the rest of the match runs in memory.
        var candidates = await claims
            .Where(x => !x.IsDeleted && x.Source == ClaimSource.Manual && x.CompanyID == companyID && x.VIN == vin)
            .ToListAsync();

        return candidates.FirstOrDefault(x => IsSameRepair(x.RepairOrderNo, x.RepairDate, repairOrderNo, repairDate, repairCompletionDate));
    }

    /// <summary>
    /// A claim is for the work order when its repair order number is the work order number (ignoring case and
    /// spaces), or its repair date falls within <see cref="RepairDateTolerance"/> of the period the work order was open.
    /// </summary>
    public static bool IsSameRepair(
        string? claimRepairOrderNo, DateTime? claimRepairDate, string? workOrderNo, DateTime? workOrderOpened, DateTime? workOrderClosed)
    {
        var claimNo = Normalize(claimRepairOrderNo);

        if (claimNo.Length > 0 && claimNo == Normalize(workOrderNo))
            return true;

        if (claimRepairDate is null)
            return false;

        var from = (workOrderOpened ?? workOrderClosed)?.Date;
        var to = (workOrderClosed ?? workOrderOpened)?.Date;

        if (from is null || to is null)
            return false;

        if (from > to)
            (from, to) = (to, from);

        var date = claimRepairDate.Value.Date;

        return date >= from.Value - RepairDateTolerance && date <= to.Value + RepairDateTolerance;
    }

    private static string Normalize(string? value) =>
        new string((value ?? "").Where(c => !char.IsWhiteSpace(c)).ToArray()).ToUpperInvariant();
}
