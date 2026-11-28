using Microsoft.EntityFrameworkCore;
using ShiftSoftware.ADP.ClaimableItems.Data.Entities;
using ShiftSoftware.ShiftEntity.EFCore;

namespace ShiftSoftware.ADP.ClaimableItems.Data.SaveHandlers;

/// <summary>
/// Gives each new item claim the next <see cref="ItemClaim.ClaimNumber"/> of its (CompanyID, ClaimableItemID) series,
/// in the same write as the claim. The series stays locked until the transaction ends, so two saves never give out
/// the same number. Declared by <see cref="Extensions.ClaimableItemsModelBuildingContributor"/>; hosts register nothing.
/// </summary>
public sealed class ItemClaimNumbering : IBeforeSaveHandler<ItemClaim>
{
    public async ValueTask BeforeSaveAsync(PendingRows<ItemClaim> rows, CancellationToken cancellationToken)
    {
        var added = rows.Where(row => row.Change == RowChange.Added).Select(row => row.Entity);

        // A fixed order, so two saves that number several series never wait on each other.
        foreach (var series in added.GroupBy(claim => (claim.CompanyID, claim.ClaimableItemID)).OrderBy(series => series.Key))
        {
            // Taken in every round: a number kept in Items does not prove the lock is still held.
            await rows.TakeLockAsync($"ItemClaimNo:{series.Key.CompanyID}:{series.Key.ClaimableItemID}", cancellationToken);

            // Claims numbered in an earlier round of this save are not written yet.
            var kept = (typeof(ItemClaimNumbering), series.Key);
            var last = Math.Max(
                await LastNumberAsync(rows.Db, series.Key.CompanyID, series.Key.ClaimableItemID, cancellationToken),
                rows.Items.TryGetValue(kept, out var given) ? (int)given! : 0);

            foreach (var claim in series)
                claim.ClaimNumber = ++last;

            rows.Items[kept] = last;
        }
    }

    private static async Task<int> LastNumberAsync(DbContext db, long? companyId, long claimableItemId, CancellationToken cancellationToken) =>
        await db.Set<ItemClaim>()
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(claim => claim.CompanyID == companyId && claim.ClaimableItemID == claimableItemId && !claim.IsDeleted)
            .MaxAsync(claim => (int?)claim.ClaimNumber, cancellationToken) ?? 0;
}
