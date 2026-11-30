using ShiftSoftware.ADP.Lookup.Services.DTOsAndModels.Service;
using ShiftSoftware.ADP.WarrantyClaims.Data.Services;
using ShiftSoftware.ADP.WarrantyClaims.Shared.Constants;
using ShiftSoftware.ADP.WarrantyClaims.Shared.DTOs;
using ShiftSoftware.ADP.WarrantyClaims.Shared.DTOs.WarrantyClaim;
using ShiftSoftware.ADP.WarrantyClaims.Shared.Enums;
using ShiftSoftware.ShiftEntity.Core;
using ShiftSoftware.ShiftEntity.Model;
using Xunit;
using Entities = ShiftSoftware.ADP.WarrantyClaims.Data.Entities;

namespace ShiftSoftware.ADP.WarrantyClaims.Data.Tests;

/// <summary>
/// A claim drafted by the system from a closed DMS work order: what the draft is built from
/// (<see cref="DmsWarrantyClaimDraftBuilder"/>), the lighter line validation it is saved under, and the DMS
/// members a form save must not touch.
/// </summary>
public class DmsWarrantyClaimDraftTests
{
    private static readonly WarrantyRatesDTO Rates = new() { PRR = 1.1m, LaborExchangeRate = 150, SubletExchangeRate = 151, PartExchangeRate = 152 };

    private static DmsWarrantyClaimDraftRequest AWorkOrder() => new()
    {
        CompanyID = 10,
        CompanyBranchID = 9,
        SourceRef = "10|JTMHV05J604123456|SDU00000491",
        VIN = "jtmhv05j604123456 ",
        RepairOrderNo = "SDU00000491",
        RepairDate = new DateTime(2026, 11, 2, 9, 0, 0),
        RepairCompletionDate = new DateTime(2026, 11, 3, 17, 30, 0),
        Odometer = 48_210,
        YearModel = 2024,
        Franchise = "TYT",
        Labor =
        [
            new() { LaborCode = "1234A", Description = "Замена насоса" },
            new() { LaborCode = "002119", Description = "Смена моторного масла" },
            new() { LaborCode = "5678B", Description = "Диагностика" },
        ],
        Parts =
        [
            new() { PartNumber = "04152-YZZD1", Quantity = 1, Description = "Фильтр масляный" },
            new() { PartNumber = "08880-85970", Quantity = 4.2m, Description = "Масло" },
            new() { PartNumber = "04152-YZZD1", Quantity = 1 },
        ],
    };

    private static FlatRateDTO AFlatRate(string code, decimal? hours2024) => new()
    {
        LaborCode = code,
        Times = new() { ["2024"] = hours2024, ["2023"] = 9.9m },
    };

    private static readonly List<FlatRateDTO> FlatRates = [AFlatRate("1234A", 1.2m), AFlatRate("5678B", 0.4m)];

    private static readonly Dictionary<string, WarrantyClaimPartPriceDTO?> PartPrices = new()
    {
        ["04152-YZZD1"] = new() { PartDescription = "OIL FILTER", WarrantyPrice = 12.5m },
        ["08880-85970"] = null,
    };

    private static WarrantyClaimDTO Build(DmsWarrantyClaimDraftRequest? request = null, List<FlatRateDTO>? flatRates = null) =>
        DmsWarrantyClaimDraftBuilder.Build(request ?? AWorkOrder(), flatRates ?? FlatRates, PartPrices, new DateTime(2024, 3, 1), Rates);

    [Fact]
    public void The_draft_is_a_vehicle_warranty_claim_with_the_work_orders_vehicle_and_dates()
    {
        var claim = Build();

        Assert.Equal(WarrantyTypes.VE.Key, claim.WarrantyType);
        Assert.Equal(OperationTypes.General, claim.OperationType);
        Assert.Equal(Franchises.Toyota.Key, claim.Franchise);

        Assert.Equal(("JTM", "HV05J", "6", "04123456"), (claim.VIN_WMI, claim.VIN_VDS, claim.VIN_CD, claim.VIN_VIS));
        Assert.Equal("JTMHV05J604123456", claim.VIN);

        Assert.Equal("SDU00000491", claim.RepairOrderNo);
        Assert.Equal(new DateTime(2026, 11, 2, 9, 0, 0), claim.RepairDate);
        Assert.Equal(new DateTime(2026, 11, 3, 17, 30, 0), claim.RepairCompletionDate);
        Assert.Equal(48_210, claim.Odometer);
        Assert.Equal(2024, claim.YearModel);
        Assert.Equal(new DateTime(2024, 3, 1), claim.DeliveryDate);

        Assert.Equal((1.1m, 150m, 151m, 152m), (claim.PRR1, claim.LaborExchangeRate, claim.SubletExchangeRate, claim.PartExchangeRate));
    }

    [Fact]
    public void Condition_cause_and_remedy_are_left_for_the_dealer_to_write_in_English()
    {
        // The labor text is Russian and these three go to the manufacturer: the form takes no Cyrillic in them.
        var claim = Build();

        Assert.Equal(("", "", ""), (claim.Condition, claim.Cause, claim.Remedy));
        Assert.Contains("Замена насоса", claim.DmsLaborText);
    }

    [Fact]
    public void Only_labor_the_flat_rate_manual_knows_is_claimed_with_its_hours_for_the_model_year()
    {
        var claim = Build();

        Assert.Equal(["1234A", "5678B"], claim.WarrantyClaimLaborLines.Select(x => x.OperationNumber));
        Assert.Equal([1.2m, 0.4m], claim.WarrantyClaimLaborLines.Select(x => x.Hour));
        Assert.All(claim.WarrantyClaimLaborLines, x => Assert.Equal("", x.PayCode));
    }

    [Fact]
    public void The_main_operation_is_the_labor_with_the_most_hours()
    {
        var claim = Build(flatRates: [AFlatRate("1234A", 0.3m), AFlatRate("5678B", 2.0m)]);

        Assert.Equal("5678B", Assert.Single(claim.WarrantyClaimLaborLines, x => x.MainOperation).OperationNumber);
    }

    [Fact]
    public void On_a_tie_or_without_hours_the_first_labor_is_the_main_operation()
    {
        var request = AWorkOrder();
        request.YearModel = null;

        var claim = Build(request);

        Assert.All(claim.WarrantyClaimLaborLines, x => Assert.Null(x.Hour));
        Assert.Equal("1234A", Assert.Single(claim.WarrantyClaimLaborLines, x => x.MainOperation).OperationNumber);
    }

    [Fact]
    public void A_labor_code_is_matched_ignoring_case_and_padding_and_claimed_once()
    {
        var request = AWorkOrder();
        request.Labor = [new() { LaborCode = " 1234a " }, new() { LaborCode = "1234A" }];

        var line = Assert.Single(Build(request).WarrantyClaimLaborLines);

        Assert.Equal("1234A", line.OperationNumber);
        Assert.True(line.MainOperation);
    }

    [Fact]
    public void Parts_are_added_up_per_part_number_and_rounded_up_to_whole_units()
    {
        var claim = Build();

        Assert.Equal(2, claim.WarrantyClaimPartLines.Count);

        var filter = Assert.Single(claim.WarrantyClaimPartLines, x => x.PartNumber == "04152-YZZD1");
        Assert.Equal(2, filter.Qty);

        var oil = Assert.Single(claim.WarrantyClaimPartLines, x => x.PartNumber == "08880-85970");
        Assert.Equal(5, oil.Qty);

        Assert.All(claim.WarrantyClaimPartLines, x =>
        {
            Assert.False(x.OFP);
            Assert.Equal("", x.PayCode);
            Assert.Equal("", x.LocalF);
        });
    }

    [Fact]
    public void A_part_takes_the_lookups_description_and_price_or_the_DMS_description_when_the_lookup_has_none()
    {
        var claim = Build();

        var found = Assert.Single(claim.WarrantyClaimPartLines, x => x.PartNumber == "04152-YZZD1");
        Assert.Equal(("OIL FILTER", 12.5m, true), (found.PartDescription, found.Price, found.FoundInLookup));

        var notFound = Assert.Single(claim.WarrantyClaimPartLines, x => x.PartNumber == "08880-85970");
        Assert.Equal(("Масло", (decimal?)null, false), (notFound.PartDescription, notFound.Price, notFound.FoundInLookup));
    }

    [Fact]
    public void A_part_the_lookup_knows_but_has_no_price_for_is_left_for_the_dealer_to_price()
    {
        var prices = new Dictionary<string, WarrantyClaimPartPriceDTO?>
        {
            ["04152-YZZD1"] = new() { PartDescription = "OIL FILTER", WarrantyPrice = null },
            ["08880-85970"] = new() { PartDescription = "ENGINE OIL", WarrantyPrice = 0 },
        };

        var claim = DmsWarrantyClaimDraftBuilder.Build(AWorkOrder(), FlatRates, prices, new DateTime(2024, 3, 1), Rates);

        // Not marked as found in the lookup: the form locks the price of a line that is.
        Assert.All(claim.WarrantyClaimPartLines, x => Assert.False(x.FoundInLookup));
        Assert.Equal("OIL FILTER", Assert.Single(claim.WarrantyClaimPartLines, x => x.PartNumber == "04152-YZZD1").PartDescription);
    }

    [Fact]
    public void Without_the_brand_the_franchise_is_left_for_the_dealer_and_every_labor_is_claimed_without_hours()
    {
        var request = AWorkOrder();
        request.Franchise = null;

        // No brand, so no flat rates were looked up.
        var claim = Build(request, flatRates: []);

        Assert.Equal("", claim.Franchise);
        Assert.Equal(["1234A", "002119", "5678B"], claim.WarrantyClaimLaborLines.Select(x => x.OperationNumber));
        Assert.All(claim.WarrantyClaimLaborLines, x => Assert.Null(x.Hour));
        Assert.Equal("1234A", Assert.Single(claim.WarrantyClaimLaborLines, x => x.MainOperation).OperationNumber);
        Assert.DoesNotContain("not in flat rate", claim.DmsLaborText);
    }

    [Theory]
    [InlineData("LEX", "LEX")]
    [InlineData("TYT", "TYT")]
    [InlineData("OTHER", "")]
    public void The_franchise_is_kept_only_when_it_is_Toyota_or_Lexus(string franchise, string expected)
    {
        var request = AWorkOrder();
        request.Franchise = franchise;

        Assert.Equal(expected, Build(request).Franchise);
    }

    [Fact]
    public void The_DMS_text_lists_every_labor_and_part_and_flags_the_labor_not_claimed()
    {
        var text = Build().DmsLaborText!;

        Assert.Contains("- 1234A Замена насоса", text);
        Assert.Contains("- 002119 Смена моторного масла [not in flat rate, not claimed]", text);
        Assert.DoesNotContain("5678B Диагностика [not in flat rate", text);
        Assert.Contains("- 08880-85970 x 4.2 Масло", text);
    }

    [Fact]
    public void A_work_order_without_a_17_character_VIN_cannot_be_drafted()
    {
        var request = AWorkOrder();
        request.VIN = "JTMHV05J6041";

        Assert.Throws<ArgumentException>(() => Build(request));
    }

    [Fact]
    public void A_draft_is_saved_without_pay_codes_local_flags_prices_or_an_OFP()
    {
        var dto = Build();
        dto.WarrantyClaimPartLines.Add(new() { PartNumber = "90430-12031", Qty = 1 });

        new WarrantyClaimService().WarrantyLinesValidationAndTransformation(ActionTypes.Insert, new Entities.WarrantyClaim(), dto, isDistributor: false, isDmsDraft: true);

        Assert.All(dto.WarrantyClaimLaborLines, x => Assert.Null(x.DistributorHour));
    }

    [Fact]
    public void A_draft_labor_line_still_needs_its_operation_number()
    {
        var dto = Build();
        dto.WarrantyClaimLaborLines.Add(new() { Hour = 1 });

        var error = Assert.Throws<ShiftEntityException>(() =>
            new WarrantyClaimService().WarrantyLinesValidationAndTransformation(ActionTypes.Insert, new Entities.WarrantyClaim(), dto, isDistributor: false, isDmsDraft: true));

        Assert.Equal("MissingLaborFields", error.AdditionalData!["ErrorCode"]);
    }

    [Fact]
    public void A_claim_from_the_form_is_still_validated_in_full()
    {
        var dto = Build();

        var error = Assert.Throws<ShiftEntityException>(() =>
            new WarrantyClaimService().WarrantyLinesValidationAndTransformation(ActionTypes.Insert, new Entities.WarrantyClaim(), dto, isDistributor: false));

        Assert.Equal("MissingLaborFields", error.AdditionalData!["ErrorCode"]);
    }

    [Fact]
    public void A_save_from_the_form_neither_sets_nor_clears_the_DMS_members()
    {
        var changedAt = new DateTimeOffset(2026, 11, 4, 8, 0, 0, TimeSpan.Zero);

        var claim = new Entities.WarrantyClaim
        {
            Source = ClaimSource.Dms,
            SourceRef = "10|VIN|SDU1",
            SourceHash = "a91f",
            DmsChange = DmsSourceChange.Changed,
            DmsChangedAt = changedAt,
            DmsLaborText = "Labor:\n- 1234A",
        };

        var dto = Build();
        dto.Source = ClaimSource.Manual;
        dto.DmsChange = DmsSourceChange.None;
        dto.DmsChangedAt = null;
        dto.DmsLaborText = "forged";

        ModuleMapper.For<Entities.WarrantyClaim, WarrantyClaimListDTO, WarrantyClaimDTO>().MapToEntity(dto, claim);

        Assert.Equal(ClaimSource.Dms, claim.Source);
        Assert.Equal("10|VIN|SDU1", claim.SourceRef);
        Assert.Equal("a91f", claim.SourceHash);
        Assert.Equal(DmsSourceChange.Changed, claim.DmsChange);
        Assert.Equal(changedAt, claim.DmsChangedAt);
        Assert.Equal("Labor:\n- 1234A", claim.DmsLaborText);
    }

    [Fact]
    public void The_form_shows_the_DMS_members()
    {
        var claim = new Entities.WarrantyClaim
        {
            Source = ClaimSource.Dms,
            DmsChange = DmsSourceChange.Reopened,
            DmsLaborText = "Labor:\n- 1234A",
            VIN_WMI = "JTM", VIN_VDS = "HV05J", VIN_CD = "6", VIN_VIS = "04123456",
        };

        var dto = ModuleMapper.For<Entities.WarrantyClaim, WarrantyClaimListDTO, WarrantyClaimDTO>().MapToView(claim);

        Assert.Equal((ClaimSource.Dms, DmsSourceChange.Reopened, "Labor:\n- 1234A"), (dto.Source, dto.DmsChange, dto.DmsLaborText));
    }

    /// <summary>The draft as the dealer completed it on the form: everything a save from the form asks for.</summary>
    private static WarrantyClaimDTO ACompletedDraft()
    {
        var dto = Build();

        dto.Condition = "Coolant leak";
        dto.Cause = "Water pump seal";
        dto.Remedy = "Replaced the water pump";

        dto.WarrantyClaimLaborLines.ForEach(x => { x.PayCode = "1"; x.Hour ??= 1.0m; });
        dto.WarrantyClaimPartLines.ForEach(x => { x.PayCode = "1"; x.LocalF = "0"; x.Price ??= 10; x.PartDescription ??= "Part"; });

        if (dto.WarrantyClaimPartLines.Count > 0)
            dto.WarrantyClaimPartLines[0].OFP = true;

        return dto;
    }

    [Fact]
    public void A_fresh_draft_cant_be_submitted_before_the_dealer_completes_it()
    {
        var problems = new WarrantyClaimService().DmsDraftProblems(new Entities.WarrantyClaim(), Build());

        // No pay codes, and Condition, Cause and Remedy are still empty.
        Assert.Contains("Required fields are missing in Labor Lines.", problems);
        Assert.True(problems.Count > 1);
    }

    [Fact]
    public void A_draft_the_dealer_completed_can_be_submitted()
    {
        Assert.Empty(new WarrantyClaimService().DmsDraftProblems(new Entities.WarrantyClaim(), ACompletedDraft()));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    public void A_completed_draft_still_needs_hours_on_every_labor_line(int? hours)
    {
        var dto = ACompletedDraft();
        dto.WarrantyClaimLaborLines[0].Hour = hours;

        Assert.True(WarrantyClaimService.MissesLaborHours(dto));
        Assert.Contains(WarrantyClaimService.MissingLaborHoursMessage, new WarrantyClaimService().DmsDraftProblems(new Entities.WarrantyClaim(), dto));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    public void A_completed_draft_still_needs_a_price_on_every_part_line(int? price)
    {
        var dto = ACompletedDraft();
        dto.WarrantyClaimPartLines[^1].Price = price;

        Assert.True(WarrantyClaimService.MissesPartPrices(dto));
        Assert.Contains(WarrantyClaimService.MissingPartPricesMessage, new WarrantyClaimService().DmsDraftProblems(new Entities.WarrantyClaim(), dto));
    }

    [Fact]
    public void A_completed_draft_with_every_part_priced_misses_no_price()
    {
        Assert.False(WarrantyClaimService.MissesPartPrices(ACompletedDraft()));
    }
}
