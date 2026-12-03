using System.Reflection;
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ShiftSoftware.ADP.Cases.Data.Extensions;
using ShiftSoftware.ADP.Cases.Shared.Enums;
using ShiftSoftware.ADP.Cases.Shared.Services;
using ShiftSoftware.ADP.Lookup.Services.DTOsAndModels.Part;
using ShiftSoftware.ADP.Lookup.Services.DTOsAndModels.Service;
using ShiftSoftware.ADP.Models.Enums;
using ShiftSoftware.ADP.WarrantyClaims.Data.Entities;
using ShiftSoftware.ADP.WarrantyClaims.Data.Extensions;
using ShiftSoftware.ADP.WarrantyClaims.Data.Repositories;
using ShiftSoftware.ADP.WarrantyClaims.Data.Services;
using ShiftSoftware.ADP.WarrantyClaims.Shared;
using ShiftSoftware.ADP.WarrantyClaims.Shared.DTOs;
using ShiftSoftware.ADP.WarrantyClaims.Shared.DTOs.WarrantyClaim;
using ShiftSoftware.ADP.WarrantyClaims.Shared.Enums;
using ShiftSoftware.ShiftEntity.Core;
using ShiftSoftware.ShiftEntity.EFCore;
using ShiftSoftware.ShiftEntity.Model;
using Xunit;

namespace ShiftSoftware.ADP.WarrantyClaims.Data.Tests;

/// <summary>
/// A claim drafted from what another system knew: what the draft holds, that one key makes one claim, that it
/// needs no signed-in user, and that it can not be submitted until the dealer has completed it on the form.
/// </summary>
public class WarrantyClaimDraftTests
{
    private const string Vin = "AAABBBBB000000001";
    private static readonly Guid Key = Guid.Parse("11111111-2222-3333-4444-555555555555");

    private static WarrantyClaimDraftRequest Request() => new()
    {
        WarrantyType = "VE",
        OperationType = OperationTypes.General,
        CompanyID = 5,
        CompanyBranchID = 9,
        IdempotencyKey = Key,
        VIN = Vin,
        RepairOrderNo = "RO-77",
        RepairDate = new DateTime(2026, 5, 10),
        RepairCompletionDate = new DateTime(2026, 5, 12),
        Odometer = 12000,
        YearModel = 2025,
        Franchise = "TYT",
        BrandHashID = "brand",
        HistoryNote = "Drafted from repair order RO-77.",
        Labor = [new() { LaborCode = "op1" }, new() { LaborCode = "OP2" }, new() { LaborCode = "OP1" }, new() { LaborCode = "NOPE" }],
        Parts =
        [
            new() { PartNumber = "P1", Quantity = 1.5m, Description = "from the source" },
            new() { PartNumber = "P1", Quantity = 1 },
            new() { PartNumber = "P2", Quantity = 2, Description = "unknown to the lookup" },
            new() { PartNumber = "P3", Quantity = 0 },
        ],
    };

    private static readonly List<FlatRateDTO> Manual =
    [
        new() { LaborCode = "OP1", Times = new() { ["2025"] = 0.5m } },
        new() { LaborCode = "OP2", Times = new() { ["2025"] = 1.2m, ["2024"] = 9m } },
    ];

    private static readonly Dictionary<string, WarrantyClaimPartPriceDTO> Prices = new()
    {
        ["P1"] = new() { PartDescription = "Filter", WarrantyPrice = 30 },
    };

    [Fact]
    public void The_draft_holds_what_the_request_and_the_lookups_know()
    {
        var dto = WarrantyClaimDraftBuilder.Build(Request(), Manual, Prices, new DateTime(2024, 1, 1), new() { PRR = 2, LaborExchangeRate = 3, SubletExchangeRate = 4, PartExchangeRate = 5 }, out var notInFlatRate);

        Assert.Equal(("AAA", "BBBBB", "0", "00000001"), (dto.VIN_WMI, dto.VIN_VDS, dto.VIN_CD, dto.VIN_VIS));
        Assert.Equal(("VE", OperationTypes.General), (dto.WarrantyType, dto.OperationType));     // the request's, not the module's
        Assert.Equal(("TYT", 2025, "RO-77", 12000), (dto.Franchise, dto.YearModel, dto.RepairOrderNo, dto.Odometer));
        Assert.Equal((2m, 3m, 4m, 5m), (dto.PRR1, dto.LaborExchangeRate, dto.SubletExchangeRate, dto.PartExchangeRate));
        Assert.Equal(("", "", ""), (dto.Condition, dto.Cause, dto.Remedy));

        // One line per code the manual knows, with the model year's hours; the one with the most hours is the main operation.
        Assert.Equal([("OP1", 0.5m, false), ("OP2", 1.2m, true)], dto.WarrantyClaimLaborLines.Select(x => (x.OperationNumber!, x.Hour!.Value, x.MainOperation)));
        Assert.Equal(["NOPE"], notInFlatRate);

        // Quantities added up and rounded up; a part the lookup does not know keeps the request's description and no price.
        Assert.Equal(
            [("P1", 3, "Filter", (decimal?)30m, true), ("P2", 2, "unknown to the lookup", null, false)],
            dto.WarrantyClaimPartLines.Select(x => (x.PartNumber!, x.Qty!.Value, x.PartDescription!, x.Price, x.FoundInLookup)));
    }

    [Fact]
    public void What_the_caller_knows_about_the_business_is_taken_as_given()
    {
        var request = Request();
        request.WarrantyType = "SSC";
        request.OperationType = OperationTypes.Paint;
        (request.Condition, request.Cause, request.Remedy) = (" Rattle ", "Loose clip", "Replaced");
        request.Labor[0].PayCode = "9";
        request.Labor[0].MainOperation = true;       // OP1, though OP2 has more hours
        request.Parts[1].PayCode = "7";
        request.Parts[0].LocalFlag = "L";

        var dto = WarrantyClaimDraftBuilder.Build(request, Manual, Prices, null, null, out _);

        Assert.Equal(("SSC", OperationTypes.Paint, "Rattle", "Loose clip", "Replaced"), (dto.WarrantyType, dto.OperationType, dto.Condition, dto.Cause, dto.Remedy));
        Assert.Equal([("OP1", "9", true), ("OP2", "", false)], dto.WarrantyClaimLaborLines.Select(x => (x.OperationNumber!, x.PayCode!, x.MainOperation)));
        Assert.Equal(("7", "L"), (dto.WarrantyClaimPartLines[0].PayCode, dto.WarrantyClaimPartLines[0].LocalF));

        request.WarrantyType = " ";
        Assert.Throws<ArgumentException>(() => WarrantyClaimDraftBuilder.Build(request, Manual, Prices, null, null, out _));
    }

    [Fact]
    public void Without_a_manual_every_labor_code_is_claimed_without_hours()
    {
        var request = Request();
        request.Franchise = null;

        var dto = WarrantyClaimDraftBuilder.Build(request, flatRates: null, Prices, null, null, out var notInFlatRate);

        Assert.Equal("", dto.Franchise);
        Assert.Equal(["OP1", "OP2", "NOPE"], dto.WarrantyClaimLaborLines.Select(x => x.OperationNumber));
        Assert.All(dto.WarrantyClaimLaborLines, x => Assert.Null(x.Hour));
        Assert.True(dto.WarrantyClaimLaborLines[0].MainOperation);
        Assert.Empty(notInFlatRate);
    }

    [Fact]
    public async Task One_key_makes_one_claim_for_its_dealer_without_a_signed_in_user()
    {
        await using var host = new Host();

        var first = await host.DraftAsync(Request());

        Assert.True(first.Created);
        Assert.Equal(["NOPE"], first.LaborCodesNotInFlatRate);

        var claim = await host.FindAsync(first.ClaimID);
        Assert.Equal((5L, 9L), (claim.CompanyID!.Value, claim.CompanyBranchID!.Value));       // the request's, not a user's
        Assert.Equal((ClaimStatus.Draft, true, Key), (claim.ClaimStatus!.Value, claim.NeedsCompletion, claim.IdempotencyKey!.Value));
        Assert.False(string.IsNullOrWhiteSpace(claim.ClaimNumber));
        Assert.Equal(Vin, claim.VIN);

        var view = await host.ViewAsync(first.ClaimID);
        Assert.Equal("Drafted from repair order RO-77.", view.StatusHistory[^1].Comment);
        Assert.Null(view.WarrantyClaimPartLines.Single(x => x.PartNumber == "P2").Price);       // stored as 0, shown as not entered

        // The same request again: the same claim, nothing written, and no lookup made.
        var lookups = host.Lookups.Calls;
        var again = await host.DraftAsync(Request());

        Assert.Equal((false, first.ClaimID, first.ClaimNumber), (again.Created, again.ClaimID, again.ClaimNumber));
        Assert.Equal(lookups, host.Lookups.Calls);
        Assert.Equal(1, await host.CountAsync());
        Assert.Equal(1, host.Lookups.BatchCalls);                                               // the parts were priced in one read

        // A deleted draft still holds its key.
        await host.DeleteAsync(first.ClaimID);
        Assert.False((await host.DraftAsync(Request())).Created);
        Assert.Equal(1, await host.CountAsync());
    }

    [Fact]
    public async Task One_run_reads_what_its_drafts_share_once_and_writes_to_no_other_claim()
    {
        await using var host = new Host();

        // Two claims of the VIN, typed in by a dealer, that disagree on the delivery date.
        var older = await host.TypeInAsync(new DateTime(2024, 1, 1));
        var newer = await host.TypeInAsync(new DateTime(2024, 2, 2));
        Assert.Equal(new DateTime(2024, 2, 2), (await host.FindAsync(older)).DeliveryDate);     // a dealer's save moves the other claims

        await host.SetDeliveryDateAsync(older, new DateTime(2024, 1, 1));

        var second = Request();
        second.IdempotencyKey = Guid.NewGuid();
        second.RepairOrderNo = "RO-78";

        var results = await host.DraftAsync(Request(), second);

        Assert.All(results, x => Assert.True(x.Created));
        Assert.Equal((1, 1, 2), (host.Lookups.RateReads, host.Lookups.ManualReads, host.Lookups.BatchCalls));

        // The draft takes the newest claim's date and leaves the older claim's as it was.
        Assert.Equal(new DateTime(2024, 2, 2), (await host.FindAsync(results[0].ClaimID)).DeliveryDate);
        Assert.Equal(new DateTime(2024, 1, 1), (await host.FindAsync(older)).DeliveryDate);
        Assert.Equal(new DateTime(2024, 2, 2), (await host.FindAsync(newer)).DeliveryDate);
    }

    [Fact]
    public async Task A_drafted_claim_is_submitted_only_after_the_dealer_completes_it_on_the_form()
    {
        await using var host = new Host();
        var id = (await host.DraftAsync(Request())).ClaimID;

        // From the claim list, which does not go through the form.
        var refused = await Assert.ThrowsAsync<ShiftEntityException>(() => host.SubmitAsync(id));
        Assert.Equal("Complete the drafted claims first", refused.Message.Title);

        // Saved from the form without the price the lookup did not have.
        var dto = Completed(await host.ViewAsync(id));
        dto.WarrantyClaimPartLines.Single(x => x.PartNumber == "P2").Price = null;
        Assert.Equal("MissingPartPrices", (await Assert.ThrowsAsync<ShiftEntityException>(() => host.SaveAsync(id, dto))).AdditionalData!["ErrorCode"]);

        await host.SaveAsync(id, Completed(await host.ViewAsync(id)));
        Assert.False((await host.FindAsync(id)).NeedsCompletion);

        await host.SubmitAsync(id);
        Assert.Equal(ClaimStatus.PendingProcess, (await host.FindAsync(id)).ClaimStatus);
    }

    [Fact]
    public async Task Completing_a_draft_is_its_delivery_dates_first_save_also_when_the_dealer_keeps_the_date()
    {
        await using var host = new Host();

        var other = await host.TypeInAsync(new DateTime(2024, 2, 2));
        var id = (await host.DraftAsync(Request())).ClaimID;

        // The other claim's date moves after the draft took it; the draft's own save moved nothing.
        await host.SetDeliveryDateAsync(other, new DateTime(2024, 1, 1));

        var dto = Completed(await host.ViewAsync(id));
        dto.PreDelivery = false;
        Assert.Equal(new DateTime(2024, 2, 2), dto.DeliveryDate);

        await host.SaveAsync(id, dto);

        // As a new claim saved with that date would: the VIN's other unverified claims take it.
        Assert.Equal(new DateTime(2024, 2, 2), (await host.FindAsync(other)).DeliveryDate);

        // Once completed, a save that keeps the date is an ordinary save and moves nothing.
        await host.SetDeliveryDateAsync(other, new DateTime(2024, 1, 1));
        await host.SaveAsync(id, await host.ViewAsync(id));
        Assert.Equal(new DateTime(2024, 1, 1), (await host.FindAsync(other)).DeliveryDate);
    }

    // What the dealer adds on the form: the pay codes, the local flags, the OFP part, the missing price and the three texts.
    private static WarrantyClaimDTO Completed(WarrantyClaimDTO dto)
    {
        dto.Condition = "C";
        dto.Cause = "C";
        dto.Remedy = "R";
        dto.PreDelivery = true;

        dto.WarrantyClaimLaborLines.ForEach(x => x.PayCode = "1");
        dto.WarrantyClaimPartLines.ForEach(x => { x.PayCode = "1"; x.LocalF = "N"; x.Price ??= 12; });
        dto.WarrantyClaimPartLines[0].OFP = true;

        return dto;
    }

    private sealed class Host : IAsyncDisposable
    {
        private readonly ServiceProvider provider;
        private readonly User user = new();

        public Lookups Lookups { get; } = new();

        public Host()
        {
            var name = Guid.NewGuid().ToString();
            var services = ModuleMapper.Services();
            services.AddDbContext<ShiftDbContext, ClaimsDb>(o => o.UseInMemoryDatabase(name));
            services.AddWarrantyClaimHistory<ClaimsDb>();
            services.AddSingleton<IModelBuildingContributor>(new CasesModelBuildingContributor(schema: null));
            services.AddSingleton<IModelBuildingContributor>(new WarrantyClaimsModelBuildingContributor(schema: null));
            services.AddSingleton<ICurrentUserProvider>(this.user);
            services.AddScoped<IdentityClaimProvider>();
            services.AddSingleton(DispatchProxy.Create<IDefaultDataLevelAccess, EveryRow>());
            services.AddSingleton<IHashIdService>(new HashIdService(Options.Create(new ShiftEntityOptions())));
            services.AddSingleton<IWarrantyClaimsCapabilityProvider, Dealer>();
            services.AddSingleton<SharedClaimService>();
            services.AddScoped<WarrantyClaimService>();
            services.AddScoped<DeliveryDateService>();

            // What a host that drafts adds.
            services.AddSingleton<IFlatRateProvider>(this.Lookups);
            services.AddSingleton<IPartLookupProvider>(this.Lookups);
            services.AddSingleton<IWarrantyRatesStore>(this.Lookups);
            services.AddScoped<WarrantyClaimDraftIntake>();

            this.provider = services.BuildServiceProvider();
        }

        public async Task<WarrantyClaimDraftResult> DraftAsync(WarrantyClaimDraftRequest request) => (await this.DraftAsync([request]))[0];

        /// <summary>As a background job runs it: nobody is signed in, and one run drafts through one intake.</summary>
        public async Task<List<WarrantyClaimDraftResult>> DraftAsync(params WarrantyClaimDraftRequest[] requests)
        {
            this.user.SignedIn = false;
            using var scope = this.provider.CreateScope();
            var intake = scope.ServiceProvider.GetRequiredService<WarrantyClaimDraftIntake>();

            var results = new List<WarrantyClaimDraftResult>();

            foreach (var request in requests)
                results.Add(await intake.CreateAsync(request));

            return results;
        }

        /// <summary>A claim of the same VIN typed in on the form, with a delivery date.</summary>
        public Task<long> TypeInAsync(DateTime deliveryDate) => this.AsDealerAsync(async claims =>
        {
            var claim = await claims.UpsertAsync(new(), new WarrantyClaimDTO
            {
                WarrantyType = "VE", Franchise = "TYT", RepairDate = new DateTime(2026, 5, 10), RepairOrderNo = "RO", Condition = "C", Cause = "C", Remedy = "R",
                VIN_WMI = Vin[..3], VIN_VDS = Vin[3..8], VIN_CD = Vin[8..9], VIN_VIS = Vin[9..], DeliveryDate = deliveryDate,
                PRR1 = 1, LaborExchangeRate = 1, PartExchangeRate = 1, SubletExchangeRate = 1,
            }, ActionTypes.Insert, null, null, true, true);

            claims.Add(claim);
            await claims.SaveChangesAsync();
            return claim.ID;
        });

        public async Task SetDeliveryDateAsync(long id, DateTime date)
        {
            using var scope = this.provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ShiftDbContext>();

            (await db.Set<WarrantyClaim>().IgnoreQueryFilters().SingleAsync(x => x.ID == id)).DeliveryDate = date;
            await db.SaveChangesAsync();
        }

        public Task<WarrantyClaimDTO> ViewAsync(long id) => this.AsDealerAsync(async claims => await claims.ViewAsync(await Find(claims, id)));

        public Task<WarrantyClaim> FindAsync(long id) => this.AsDealerAsync(claims => Find(claims, id));

        public Task SaveAsync(long id, WarrantyClaimDTO dto) => this.AsDealerAsync(async claims =>
        {
            await claims.UpsertAsync(await Find(claims, id), dto, ActionTypes.Update, null, null, true, true);
            await claims.SaveChangesAsync();
            return 0;
        });

        public Task SubmitAsync(long id) => this.AsDealerAsync(async claims =>
        {
            await claims.UpdateClaimStatusAsync([await Find(claims, id)], UpdateStatusActionTypes.SubmitToDistributor, null);
            return 0;
        });

        public Task DeleteAsync(long id) => this.AsDealerAsync(async claims =>
        {
            (await Find(claims, id)).IsDeleted = true;
            await claims.SaveChangesAsync();
            return 0;
        });

        public async Task<int> CountAsync()
        {
            using var scope = this.provider.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<ShiftDbContext>().Set<WarrantyClaim>().IgnoreQueryFilters().CountAsync();
        }

        private async Task<T> AsDealerAsync<T>(Func<WarrantyClaimRepository, Task<T>> act)
        {
            this.user.SignedIn = true;
            using var scope = this.provider.CreateScope();

            return await act(scope.ServiceProvider.GetRequiredService<WarrantyClaimRepository>());
        }

        private static async Task<WarrantyClaim> Find(WarrantyClaimRepository claims, long id) => (await claims.FindAsync(id, null, true, true))!;

        public ValueTask DisposeAsync() => this.provider.DisposeAsync();
    }

    private sealed class Lookups : IFlatRateProvider, IPartLookupProvider, IWarrantyRatesStore
    {
        public int Calls => this.RateReads + this.ManualReads + this.BatchCalls;
        public int RateReads { get; private set; }
        public int ManualReads { get; private set; }
        public int BatchCalls { get; private set; }

        public Task<FlatRateLookupResult> GetFlatRatesAsync(string vds, string? wmi, string brandHashId)
        {
            this.ManualReads++;
            Assert.Equal(("BBBBB", "AAA", "brand"), (vds, wmi, brandHashId));
            return Task.FromResult(new FlatRateLookupResult { FlatRates = Manual });
        }

        public Task<PartLookupDTO> LookupAsync(string partNumber) => throw new InvalidOperationException("A draft prices its parts in one read.");

        public Task<IReadOnlyDictionary<string, WarrantyClaimPartPriceDTO>> LookupForClaimAsync(IReadOnlyCollection<string> partNumbers, WarrantyClaimPartLookupContext context)
        {
            this.BatchCalls++;
            Assert.Equal(["P1", "P2", "P3"], partNumbers);
            Assert.Equal(9, context.CompanyBranchID);
            return Task.FromResult<IReadOnlyDictionary<string, WarrantyClaimPartPriceDTO>>(Prices);
        }

        public Task<WarrantyRatesDTO?> GetCurrentAsync()
        {
            this.RateReads++;
            return Task.FromResult<WarrantyRatesDTO?>(new() { PRR = 1, LaborExchangeRate = 1, SubletExchangeRate = 1, PartExchangeRate = 1 });
        }

        public Task<WarrantyRatesPersistResult> PersistExportRatesAsync(string ratesJson, long? userId) => throw new NotSupportedException();
    }

    private class Dealer : IWarrantyClaimsCapabilityProvider { public bool IsDistributor => false; }

    private class ClaimsDb(DbContextOptions<ClaimsDb> options) : ShiftDbContext(options);

    private class User : ICurrentUserProvider
    {
        public bool SignedIn { get; set; }

        public ClaimsPrincipal? GetUser() => this.SignedIn
            ? new(new ClaimsIdentity(
            [
                new(ClaimTypes.NameIdentifier, "7"),
                new(ClaimTypes.GivenName, "Pat"),
                new(Constants.CompanyIdClaim, "5"),
                new(Constants.CompanyBranchIdClaim, "9"),
            ], "test"))
            : null;
    }

    private class EveryRow : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args) =>
            method!.ReturnType == typeof(bool) ? true : args!.Single(method.ReturnType.IsInstanceOfType);
    }
}
