using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ShiftSoftware.ADP.Cases.Data.Extensions;
using ShiftSoftware.ADP.ClaimableItems.Data.Entities;
using ShiftSoftware.ADP.ClaimableItems.Data.Extensions;
using ShiftSoftware.ShiftEntity.EFCore;
using Xunit;

namespace ShiftSoftware.ADP.ClaimableItems.Data.Tests;

/// <summary>Item claim numbers, on a SQLite file so that the series lock and the rollbacks are real.</summary>
public sealed class ItemClaimNumberingTests : IAsyncLifetime
{
    private readonly string file = Path.Combine(Path.GetTempPath(), $"adp-item-claim-numbering-{Guid.NewGuid():N}.db");
    private ServiceProvider provider = default!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Each_series_counts_on_from_its_own_last_number_in_any_save()
    {
        await SaveAsync(Claim(1, 10), Claim(1, 10), Claim(2, 10), Claim(1, 11));
        await SaveAsync(Claim(1, 10));

        Assert.Equal([(1, 10, 1), (1, 10, 2), (2, 10, 1), (1, 11, 1), (1, 10, 3)], await NumbersAsync());
    }

    [Fact]
    public async Task Claims_saved_at_the_same_time_get_different_numbers()
    {
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            for (var i = 0; i < 5; i++)
                await SaveAsync(Claim(1, 10));
        }, Ct)));

        Assert.Equal(Enumerable.Range(1, 20), (await NumbersAsync()).Select(x => x.Number).Order());
    }

    [Fact]
    public async Task A_rolled_back_or_failed_save_gives_out_no_number()
    {
        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ShiftDbContext>();
            await using var transaction = await db.Database.BeginTransactionAsync(Ct);
            db.Add(Claim(1, 10));
            await db.SaveChangesAsync(Ct);
            await transaction.RollbackAsync(Ct);
        }

        await Assert.ThrowsAsync<DbUpdateException>(() => SaveAsync(Claim(1, 10), new ItemClaim { CompanyID = 1, ClaimableItemID = 10, VIN = null! }));

        await SaveAsync(Claim(1, 10));

        Assert.Equal([(1, 10, 1)], await NumbersAsync());
    }

    private static ItemClaim Claim(long companyID, long claimableItemID) =>
        new() { CompanyID = companyID, ClaimableItemID = claimableItemID, CampaignID = 1, VIN = "JTDBR32E0X0000001" };

    private async Task SaveAsync(params ItemClaim[] claims)
    {
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShiftDbContext>();
        db.AddRange(claims);
        await db.SaveChangesAsync(Ct);
    }

    private async Task<List<(long? Company, long Item, int Number)>> NumbersAsync()
    {
        await using var scope = provider.CreateAsyncScope();
        var claims = await scope.ServiceProvider.GetRequiredService<ShiftDbContext>().Set<ItemClaim>()
            .OrderBy(x => x.ID)
            .Select(x => new { x.CompanyID, x.ClaimableItemID, x.ClaimNumber })
            .ToListAsync(Ct);

        return claims.Select(x => (x.CompanyID, x.ClaimableItemID, x.ClaimNumber)).ToList();
    }

    public async ValueTask InitializeAsync()
    {
        var services = new ServiceCollection();
        services.AddDbContext<ShiftDbContext, NumberingDb>(o => o.UseSqlite(
            new SqliteConnectionStringBuilder { DataSource = file, ForeignKeys = false, DefaultTimeout = 30 }.ToString()));
        services.AddSingleton<IModelBuildingContributor>(new CasesModelBuildingContributor(schema: null));
        services.AddSingleton<IModelBuildingContributor>(new ClaimableItemsModelBuildingContributor(schema: null));
        provider = services.BuildServiceProvider();

        await using var scope = provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ShiftDbContext>().Database.EnsureCreatedAsync(Ct);
    }

    public async ValueTask DisposeAsync()
    {
        await provider.DisposeAsync();
        SqliteConnection.ClearAllPools();
        File.Delete(file);
    }

    private class NumberingDb(DbContextOptions<NumberingDb> options) : ShiftDbContext(options);
}
