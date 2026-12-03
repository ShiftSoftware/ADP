using ShiftSoftware.ADP.Lookup.Services.DTOsAndModels.Service;
using ShiftSoftware.ADP.WarrantyClaims.Data.Repositories;
using ShiftSoftware.ADP.WarrantyClaims.Shared;
using ShiftSoftware.ADP.WarrantyClaims.Shared.DTOs;
using ShiftSoftware.ADP.WarrantyClaims.Shared.DTOs.WarrantyClaim;
using ShiftSoftware.ShiftEntity.Core;
using ShiftSoftware.ShiftEntity.Model;

namespace ShiftSoftware.ADP.WarrantyClaims.Data.Services;

/// <summary>
/// Drafts a warranty claim from a repair another system recorded, for the dealer to complete: the flat-rate
/// hours, the part descriptions and prices, the delivery date and the warranty rates are looked up the way the
/// claim form looks them up, then <see cref="WarrantyClaimRepository.CreateDraftAsync"/> saves the draft.
/// <para>
/// A host that drafts registers this class with its <see cref="IFlatRateProvider"/>,
/// <see cref="IPartLookupProvider"/> and <see cref="IWarrantyRatesStore"/>. It needs no signed-in user: the
/// request names the company and branch. Which repairs to draft, and what to do when one changes afterwards,
/// is the host's.
/// </para>
/// <para>
/// One instance remembers what does not differ between drafts (the rates, a branch's currency, a model's
/// flat-rate manual), so a run that drafts several claims through one instance reads each once.
/// </para>
/// </summary>
public class WarrantyClaimDraftIntake
{
    private readonly WarrantyClaimRepository claims;
    private readonly DeliveryDateService deliveryDateService;
    private readonly IFlatRateProvider flatRateProvider;
    private readonly IPartLookupProvider partLookupProvider;
    private readonly IWarrantyRatesStore ratesStore;

    private WarrantyRatesDTO? rates;
    private readonly Dictionary<(long BranchID, string? Franchise), WarrantyClaimCurrencyDTO> currencies = new();
    private readonly Dictionary<(string VDS, string WMI, string Brand), List<FlatRateDTO>> manuals = new();

    public WarrantyClaimDraftIntake(
        WarrantyClaimRepository claims,
        DeliveryDateService deliveryDateService,
        IFlatRateProvider flatRateProvider,
        IPartLookupProvider partLookupProvider,
        IWarrantyRatesStore ratesStore)
    {
        this.claims = claims;
        this.deliveryDateService = deliveryDateService;
        this.flatRateProvider = flatRateProvider;
        this.partLookupProvider = partLookupProvider;
        this.ratesStore = ratesStore;
    }

    public async Task<WarrantyClaimDraftResult> CreateAsync(WarrantyClaimDraftRequest request)
    {
        if (request.IdempotencyKey == Guid.Empty)
            throw new ArgumentException("A draft request needs an idempotency key.", nameof(request));

        // Before any lookup: a request made again costs one narrow read.
        if (await this.claims.FindDraftedAsync(request.IdempotencyKey) is { } existing)
            return new WarrantyClaimDraftResult { ClaimID = existing.ID, ClaimNumber = existing.ClaimNumber, Created = false };

        var vin = (request.VIN ?? "").Trim().ToUpperInvariant();

        if (vin.Length != 17)
            throw new ArgumentException($"A draft needs a 17-character VIN, got '{request.VIN}'.", nameof(request));

        this.rates ??= await this.ratesStore.GetCurrentAsync();

        // The claim form refuses to save a claim without them, so a draft without them could never be completed.
        if (this.rates is null || this.rates.PRR == 0 || this.rates.LaborExchangeRate == 0 || this.rates.SubletExchangeRate == 0 || this.rates.PartExchangeRate == 0)
        {
            this.rates = null;

            throw new ShiftEntityException(new Message("Warranty rates not configured", "The P.R.R. and exchange rates are not set up."),
                additionalData: new Dictionary<string, object> { ["ErrorCode"] = "WarrantyRatesNotConfigured" });
        }

        var flatRates = await this.GetManualAsync(vin, request.BrandHashID);

        // Parts are priced in the currency the claim will get, as the form prices them.
        var currency = await this.GetCurrencyAsync(request.CompanyBranchID, request.Franchise?.Trim());

        var partNumbers = request.Parts
            .Select(x => x.PartNumber?.Trim())
            .Where(x => !string.IsNullOrEmpty(x))
            .Select(x => x!)
            .Distinct()
            .ToList();

        var partPrices = partNumbers.Count == 0
            ? new Dictionary<string, WarrantyClaimPartPriceDTO>()
            : await this.partLookupProvider.LookupForClaimAsync(partNumbers, new WarrantyClaimPartLookupContext
            {
                CompanyBranchID = request.CompanyBranchID,
                Currency = currency.Currency,
                CurrencyRate = currency.CurrencyRate ?? 0,
            });

        var deliveryDate = await this.deliveryDateService.EvaluateAsync(vin, excludeClaimId: null);

        var dto = WarrantyClaimDraftBuilder.Build(
            request, flatRates, partPrices, deliveryDate.VerifiedDate ?? deliveryDate.SuggestedDate, this.rates, out var notInFlatRate);

        var claim = await this.claims.CreateDraftAsync(dto, request.CompanyID, request.CompanyBranchID, currency, request.IdempotencyKey, request.HistoryNote);

        return new WarrantyClaimDraftResult
        {
            ClaimID = claim.ID,
            ClaimNumber = claim.ClaimNumber,
            Created = claim.Created,
            LaborCodesNotInFlatRate = claim.Created ? notInFlatRate : new(),
        };
    }

    // The flat-rate manual is per brand and model: without the brand there is nothing to read.
    private async Task<List<FlatRateDTO>?> GetManualAsync(string vin, string? brandHashID)
    {
        if (string.IsNullOrWhiteSpace(brandHashID))
            return null;

        var key = (VDS: vin[3..8], WMI: vin[..3], Brand: brandHashID.Trim());

        if (!this.manuals.TryGetValue(key, out var manual))
            this.manuals[key] = manual = (await this.flatRateProvider.GetFlatRatesAsync(key.VDS, key.WMI, key.Brand)).FlatRates;

        return manual;
    }

    private async Task<WarrantyClaimCurrencyDTO> GetCurrencyAsync(long companyBranchID, string? franchise)
    {
        if (!this.currencies.TryGetValue((companyBranchID, franchise), out var currency))
            this.currencies[(companyBranchID, franchise)] = currency = await this.claims.GetDraftCurrencyAsync(companyBranchID, franchise);

        return currency;
    }
}
