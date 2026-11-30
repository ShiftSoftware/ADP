using Microsoft.EntityFrameworkCore;

namespace ShiftSoftware.ADP.Darlastic.Data.Services;

/// <summary>
/// The persisted golden-customer rows of a host that adopted them (<see cref="DarlasticViews.CreateGoldenCustomerRowsSql"/>):
/// the table the <c>GoldenCustomer</c> view then reads. The registry is the truth and the table a copy of it, so
/// the host refreshes it after every committed resolve, and whenever a resolve ran outside the host.
/// </summary>
public static class GoldenCustomerRows
{
    /// <summary>What a refresh did: the rows the table holds, and how many it added, changed or removed.</summary>
    public sealed record Refresh(int Rows, int Written);

    /// <summary>
    /// Bring the table to what the registry holds, writing only the rows that differ
    /// (<see cref="DarlasticViews.UpdateGoldenCustomerRowsSql"/>). Returns the number of rows it now holds. Runs
    /// without a command timeout (it unpacks every golden payload: seconds at ~960K goldens); the context's own
    /// timeout is put back after.
    /// </summary>
    public static async Task<int> RefreshAsync(DbContext db, string schema = "Darlastic", CancellationToken ct = default) =>
        (await UpdateAsync(db, schema, ct)).Rows;

    /// <summary><see cref="RefreshAsync"/>, also saying how many rows it wrote or removed.</summary>
    public static async Task<Refresh> UpdateAsync(DbContext db, string schema = "Darlastic", CancellationToken ct = default)
    {
        var timeout = db.Database.GetCommandTimeout();
        db.Database.SetCommandTimeout(0);
        try
        {
            int written = await db.Database.ExecuteSqlRawAsync(DarlasticViews.UpdateGoldenCustomerRowsSql(schema), ct);
            int rows = await db.Database.SqlQueryRaw<int>($"SELECT COUNT(*) AS Value FROM [{schema}].[GoldenCustomerRow]").SingleAsync(ct);
            return new Refresh(rows, Math.Max(written, 0));
        }
        finally
        {
            db.Database.SetCommandTimeout(timeout);
        }
    }
}
