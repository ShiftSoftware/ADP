using Microsoft.EntityFrameworkCore;
using ShiftEntity.Print;
using ShiftSoftware.ADP.Cases.Data.Printing;
using ShiftSoftware.ADP.Cases.Shared;
using ShiftSoftware.ADP.Cases.Shared.Enums;
using ShiftSoftware.ADP.Cases.Shared.Printing;
using ShiftSoftware.ADP.Cases.Shared.Services;
using ShiftSoftware.ADP.Models.Enums;
using ShiftSoftware.ADP.WarrantyClaims.Data.Entities;
using ShiftSoftware.ADP.WarrantyClaims.Data.Printing;
using ShiftSoftware.ADP.WarrantyClaims.Data.Services;
using ShiftSoftware.ADP.WarrantyClaims.Shared;
using ShiftSoftware.ADP.WarrantyClaims.Shared.DTOs;
using ShiftSoftware.ADP.WarrantyClaims.Shared.DTOs.WarrantyClaim;
using ShiftSoftware.ADP.WarrantyClaims.Shared.Enums;
using ShiftSoftware.ShiftEntity.Core;
using ShiftSoftware.ShiftEntity.Core.Flags;
using ShiftSoftware.ShiftEntity.EFCore;
using ShiftSoftware.ShiftEntity.Model;
using ShiftSoftware.ShiftEntity.Model.Enums;

namespace ShiftSoftware.ADP.WarrantyClaims.Data.Repositories;

/// <summary>
/// The warranty claim repository: line replacement, service validation, delivery-date race check +
/// propagation, status transitions and manufacturer CSV export.
/// </summary>
/// <remarks>
/// CONSUMER SEAMS:
/// <list type="bullet">
/// <item><see cref="GetDealerShortCodeAsync"/> — the dealer ShortCode used for claim-number auto-numbering on
/// insert. Default (Phase 3 Slice 3.6): the consumer's <see cref="ICompanyInfoProvider"/> registration
/// (branch ShortCode); empty when none is registered. Virtual for per-repository overrides.</item>
/// <item><see cref="ExportManufacturerCSV(string, WarrantyRatesDTO, List{WarrantyClaim})"/> — virtual;
/// the base does the claim mutation + CSV and is the single export entry point. The consumer's
/// warranty-rates persistence (audit-upsert + response echo) rides the
/// <see cref="IWarrantyRatesStore"/> seam, which the module controller invokes BEFORE this method
/// (Phase 3 Slice 3.3) — no derived-repository wrapping.</item>
/// </list>
/// Printing (<see cref="PrintAsync"/> / <see cref="PrintManuufacturerInvoiceAsync"/>) is module-owned
/// (Phase 3 Slice 3.2): embedded .frx (overridable via <c>WarrantyClaimsApiOptions.ReportOverrides</c>)
/// rendered with the consumer's <see cref="Cases.Shared.Printing.ICompanyInfoProvider"/> (required) and
/// <see cref="Cases.Shared.Printing.IPrintoutDateFormatter"/> (module default).
/// </remarks>
public class WarrantyClaimRepository :
    ShiftRepository<ShiftDbContext, WarrantyClaim, WarrantyClaimListDTO, WarrantyClaimDTO>,
    IShiftEntityPrepareForReplicationAsync<WarrantyClaim>
{
    protected bool isDistributor = false;

    //public bool shouldIncludeCSVEntries = false;
    public bool shouldIncludeLaborLines = false;
    public bool shouldIncludeSubletLines = false;
    public bool shouldIncludePartLines = false;

    private readonly WarrantyClaimService warrantyClaimService;
    private readonly SharedClaimService sharedClaimService;
    private readonly IWarrantyClaimsCapabilityProvider capabilityProvider;
    private readonly DeliveryDateService deliveryDateService;

    public WarrantyClaimRepository(
        ShiftDbContext db,
        WarrantyClaimService warrantyClaimService,
        IWarrantyClaimsCapabilityProvider capabilityProvider,
        SharedClaimService sharedClaimService,
        DeliveryDateService deliveryDateService
    ) : base(db, r =>
    {
        r.IncludeRelatedEntitiesWithFindAsync(
            x => x.Include(y => y.WarrantyClaimLaborLines),
            x => x.Include(y => y.WarrantyClaimSubletLines),
            x => x.Include(y => y.WarrantyClaimPartLines)
            //,x => x.Include(y => y.WarrantyClaimCSVEntries) //Required for deleting existing CSV entries before adding new ones
        );

        // The maps - the claim's shared view/write map (its line collections replaced, see there) and this list's
        // columns - are in Mappers/WarrantyClaimsMapper.cs.
    })
    {
        this.warrantyClaimService = warrantyClaimService;
        this.capabilityProvider = capabilityProvider;
        this.sharedClaimService = sharedClaimService;

        this.isDistributor = this.capabilityProvider.IsDistributor;
        this.deliveryDateService = deliveryDateService;
    }

    /// <summary>
    /// Resolves the dealer ShortCode used to stamp DealerCode / drive claim-number auto-numbering on
    /// insert. Consumer seam (Phase 3 Slice 3.6): the default resolves the consumer's
    /// <see cref="ICompanyInfoProvider"/> lazily (the same registration the module printouts use) and
    /// returns the branch's <see cref="Cases.Shared.Printing.CompanyPrintInfo.ShortCode"/>, so a host
    /// that registers the seam needs no derived repository. When no provider is registered the
    /// pre-3.6 module default (empty string) applies. Kept virtual for consumers that want a
    /// per-repository override.
    /// </summary>
    protected virtual async Task<string> GetDealerShortCodeAsync(long companyBranchID)
    {
        if (PrintingServices.GetService<ICompanyInfoProvider>(this.db) is not { } companyInfoProvider)
            return string.Empty;

        return (await companyInfoProvider.GetBranchAsync("en", companyBranchID)).ShortCode;
    }

    public async ValueTask<WarrantyClaim> PrepareForReplicationAsync(WarrantyClaim entity, ReplicationChangeType changeType)
    {
        var q = await this.GetIQueryable(disableDefaultDataLevelAccess: true, disableGlobalFilters: true);

        var newEntity = await q
            .Include(x => x.WarrantyClaimLaborLines)
            .FirstOrDefaultAsync(x => x.ID == entity.ID);

        return newEntity!;
    }

    public override async ValueTask<IQueryable<WarrantyClaim>> GetIQueryable(DateTimeOffset? asOf = null, List<string>? includes = null, bool disableDefaultDataLevelAccess = false, bool disableGlobalFilters = false)
    {
        var q = await base.GetIQueryable(asOf: asOf, includes: includes, disableDefaultDataLevelAccess: disableDefaultDataLevelAccess, disableGlobalFilters: disableGlobalFilters);

        //if (shouldIncludeCSVEntries)
        //    q = q.Include(x => x.WarrantyClaimCSVEntries);

        if (shouldIncludeLaborLines)
            q = q.Include(x => x.WarrantyClaimLaborLines);

        if (shouldIncludeSubletLines)
            q = q.Include(x => x.WarrantyClaimSubletLines);

        if (shouldIncludePartLines)
            q = q.Include(x => x.WarrantyClaimPartLines);

        return q;
    }

    public override IQueryable<WarrantyClaimListDTO> MapToList(IQueryable<WarrantyClaim> queryable, MappingContext context = default)
    {
        var list = base.MapToList(queryable, context);

        return isDistributor ? list : DealerClaimList.WithoutDistributorFigures(list);
    }

    public override async ValueTask<WarrantyClaimDTO> ViewAsync(WarrantyClaim entity)
    {
        var dto = await base.ViewAsync(entity);

        if (!isDistributor)
        {
            dto.WarrantyClaimLaborLines.ForEach(x => x.DistributorHour = null);
            dto.WarrantyClaimSubletLines.ForEach(x => x.DistributorAmount = null);
            dto.WarrantyClaimPartLines.ForEach(x => x.DistributorPrice = null);
            dto.LaborRateDistributor = null;
            dto.ManufacturerStatus = null;
            dto.ManufacturerErrorMessage = null;
        }

        // Stored as 0 because the columns take no null: shown as not entered, so the dealer has to enter them.
        if (entity.NeedsCompletion)
        {
            foreach (var line in dto.WarrantyClaimLaborLines)
                if (line.Hour == 0) line.Hour = null;

            foreach (var line in dto.WarrantyClaimPartLines)
                if (line.Price == 0) line.Price = null;
        }

        dto.StatusHistory = await WarrantyClaimHistory.Instance.ReadAsync(this.db, entity.ID, isDistributor);

        return dto;
    }

    public override ValueTask<WarrantyClaim> UpsertAsync(WarrantyClaim entity, WarrantyClaimDTO dto, ActionTypes actionType, long? userId, Guid? idempotencyKey, bool disableDefaultDataLevelAccess, bool disableGlobalFilters) =>
        this.SaveAsync(entity, dto, actionType, userId, idempotencyKey, disableDefaultDataLevelAccess, disableGlobalFilters, draftCurrency: null);

    /// <param name="draftCurrency">
    /// Set when the claim is made for a dealer by <see cref="CreateDraftAsync"/>, not saved from the form: the
    /// currency its parts were priced in.
    /// </param>
    private async ValueTask<WarrantyClaim> SaveAsync(WarrantyClaim entity, WarrantyClaimDTO dto, ActionTypes actionType, long? userId, Guid? idempotencyKey, bool disableDefaultDataLevelAccess, bool disableGlobalFilters, WarrantyClaimCurrencyDTO? draftCurrency)
    {
        var draft = draftCurrency is not null;

        // A draft is the dealer's claim, whoever runs the code that makes it.
        var isDistributor = this.isDistributor && !draft;

        if (actionType == ActionTypes.Update)
        {
            this.db.Set<WarrantyClaimLaborLine>().RemoveRange(entity.WarrantyClaimLaborLines.ToList());
            this.db.Set<WarrantyClaimSubletLine>().RemoveRange(entity.WarrantyClaimSubletLines.ToList());
            this.db.Set<WarrantyClaimPartLine>().RemoveRange(entity.WarrantyClaimPartLines.ToList());
            //this.db.WarrantyClaimCSVEntry.RemoveRange(entity.WarrantyClaimCSVEntries.ToList());
        }

        // First, because the line transformation and the totals the DTO computes need the currency and rate.
        // A new claim has no branch yet (the base upsert stamps it from the same claim), unless it was drafted for one.
        var companyBranchID = actionType == ActionTypes.Insert
            ? entity.CompanyBranchID ?? this.identityClaimProvider.GetCompanyBranchID()
            : entity.CompanyBranchID;

        if (draftCurrency is not null)
            WarrantyClaimService.ApplyCurrency(dto, draftCurrency);
        else
            await this.warrantyClaimService.ApplyCurrencyAsync(actionType, entity, dto, companyBranchID, canSetRate: isDistributor, this.GetCurrentCurrencyRateAsync, this.GetCurrentLaborRateAsync);

        // The dealer completing a drafted claim: its unknown hours and prices were stored as 0.
        var completing = !draft && !isDistributor && actionType == ActionTypes.Update && entity.NeedsCompletion;

        if (completing && WarrantyClaimService.MissesLaborHours(dto))
            throw new ShiftEntityException(new Message("Error in Labor Lines", WarrantyClaimService.MissingLaborHoursMessage),
                additionalData: new Dictionary<string, object> { ["ErrorCode"] = "MissingLaborHours" });

        if (completing && WarrantyClaimService.MissesPartPrices(dto))
            throw new ShiftEntityException(new Message("Error in Part Lines", WarrantyClaimService.MissingPartPricesMessage),
                additionalData: new Dictionary<string, object> { ["ErrorCode"] = "MissingPartPrices" });

        this.warrantyClaimService.WarrantyLinesValidationAndTransformation(actionType, entity, dto, isDistributor, draft);

        //Make sure all validations and transformations are done in the service and not here
        //The service is being tested.

        await this.warrantyClaimService.ValidationAndAssignCalculatedFieldsAsync(actionType, entity, dto, isDistributor);

        var oldDeliveryDate = actionType == ActionTypes.Insert ? null : entity.DeliveryDate;
        var newDeliveryDate = dto.DeliveryDate;

        // A draft takes the date its VIN's claims already have, unchecked, and writes to no other claim. The
        // dealer's completing save is that date's first save: it is checked and applied as a new claim's is,
        // also when the dealer left the date as drafted.
        var deliveryDateChanged = !draft && (completing || oldDeliveryDate != newDeliveryDate);

        if (deliveryDateChanged && newDeliveryDate.HasValue)
        {
            var verifiedDate = await this.deliveryDateService.GetVerifiedDeliveryDateAsync(
                dto.VIN,
                excludeClaimId: actionType == ActionTypes.Insert ? null : entity.ID
            );

            if (verifiedDate.HasValue && verifiedDate.Value != newDeliveryDate.Value)
            {
                throw new ShiftEntityException(new Message(
                    "Operation Prevented",
                    "A verified Delivery Date already exists for this VIN. Please reload the claim and try again."),
                    additionalData: new Dictionary<string, object> { ["ErrorCode"] = "VerifiedDeliveryDateConflict" }
                );
            }
        }

        var stored = new { entity.ClaimStatus, entity.ManufacturerStatus, entity.ManufacturerErrorMessage, entity.ProcessDate, entity.DistributorErrorMessage, entity.InvoiceNo };

        var upserted = await base.UpsertAsync(entity, dto, actionType, userId, idempotencyKey, disableDefaultDataLevelAccess, disableGlobalFilters);

        // A save moves nothing: the actions, the certificates and the exports do. The service has given a new claim its
        // first statuses. The distributor's form edits the invoice number. A dealer's form has no manufacturer side.
        if (actionType == ActionTypes.Update)
        {
            upserted.ClaimStatus = stored.ClaimStatus;
            upserted.ManufacturerStatus = stored.ManufacturerStatus;
            upserted.ManufacturerErrorMessage = stored.ManufacturerErrorMessage;
        }

        upserted.ProcessDate = stored.ProcessDate;
        upserted.DistributorErrorMessage = stored.DistributorErrorMessage;

        if (!isDistributor)
            upserted.InvoiceNo = stored.InvoiceNo;

        upserted.HasAttachment = dto?.Attachments?.Count > 0;

        if (draft)
            upserted.NeedsCompletion = true;
        else if (completing)
            upserted.NeedsCompletion = false;

        this.warrantyClaimService.UpdateCurrencyAmounts(upserted);
        this.warrantyClaimService.KeepExportRounding(upserted);

        if (actionType == ActionTypes.Insert)
        {
            var q = await this.GetIQueryable(disableDefaultDataLevelAccess: true, disableGlobalFilters: true);

            var dealerShortCode = await this.GetDealerShortCodeAsync(upserted.CompanyBranchID!.Value);

            await this.warrantyClaimService.AutoGenerateFieldsAsync(q, upserted, dealerShortCode);
        }

        // The sibling claims are tracked, so the caller's one save writes them with this claim.
        if (deliveryDateChanged && newDeliveryDate.HasValue)
            await this.deliveryDateService.PropagateDeliveryDateAsync(
                upserted.VIN,
                currentClaimId: upserted.ID,
                newDeliveryDate.Value
            );

        // A draft has no distributor hours yet: the dealer's first save derives them and generates the lines.
        if (!draft)
            this.GenerateCSVEntries(entity);

        return upserted;
    }

    /// <summary>
    /// Saves a claim another system asked for, as the dealer's <see cref="ClaimStatus.Draft"/> under the given
    /// company and branch, numbered like any new claim. It is checked as a draft
    /// (<see cref="WarrantyClaimService.WarrantyLinesValidationAndTransformation"/>) and marked
    /// <see cref="WarrantyClaim.NeedsCompletion"/>; the dealer's save from the form checks it in full.
    /// <para>
    /// One claim per <paramref name="idempotencyKey"/>, for good. The key's unique index is what holds that, so
    /// this does not look first: a caller that expects repeats asks <see cref="FindDraftedAsync"/> before it
    /// does any work, as <see cref="WarrantyClaimDraftIntake"/> does. A key that has already made a claim,
    /// deleted or not, returns that claim with <c>Created</c> false.
    /// </para>
    /// Runs without a signed-in user, so data-level access and the global filters are bypassed for this insert.
    /// </summary>
    /// <param name="currency">From <see cref="GetDraftCurrencyAsync"/>: the currency the DTO's parts were priced in.</param>
    public async Task<(long ID, string ClaimNumber, bool Created)> CreateDraftAsync(WarrantyClaimDTO dto, long companyID, long companyBranchID, WarrantyClaimCurrencyDTO currency, Guid idempotencyKey, string? historyNote = null)
    {
        if (idempotencyKey == Guid.Empty)
            throw new ArgumentException("A drafted claim needs an idempotency key.", nameof(idempotencyKey));

        if (companyID <= 0 || companyBranchID <= 0)
            throw new ArgumentException("A drafted claim needs its dealer company and branch.");

        // The base upsert stamps company and branch only where they are unset, so these stand.
        var entity = new WarrantyClaim { CompanyID = companyID, CompanyBranchID = companyBranchID };

        entity = await this.SaveAsync(entity, dto, ActionTypes.Insert, userId: null, idempotencyKey,
            disableDefaultDataLevelAccess: true, disableGlobalFilters: true, draftCurrency: currency);

        this.Add(entity);

        // Said here because a host that drafts may not record the history of its saves; one that does finds
        // this line pending and adds no second one.
        WarrantyClaimHistory.Instance.Record(this.db, historyNote);

        try
        {
            await this.SaveChangesAsync();
        }
        catch (DuplicateIdempotencyKeyException)
        {
            // The key had already made a claim: the unique index kept that one.
            this.db.ChangeTracker.Clear();

            if (await this.FindDraftedAsync(idempotencyKey) is { } winner)
                return (winner.ID, winner.ClaimNumber, false);

            throw;
        }

        return (entity.ID, entity.ClaimNumber, true);
    }

    /// <summary>The claim a key has already made, deleted or not. One narrow read: no lines are loaded.</summary>
    public async Task<(long ID, string ClaimNumber)?> FindDraftedAsync(Guid idempotencyKey)
    {
        var q = await this.GetIQueryable(disableDefaultDataLevelAccess: true, disableGlobalFilters: true);

        var found = await q
            .Where(x => x.IdempotencyKey == idempotencyKey)
            .Select(x => new { x.ID, x.ClaimNumber })
            .FirstOrDefaultAsync();

        return found is null ? null : (found.ID, found.ClaimNumber);
    }

    private async Task<decimal?> GetCurrentCurrencyRateAsync(string currency) =>
        (await WarrantyCurrencyRateRepository.CurrentAsync(this.db.Set<WarrantyCurrencyRate>(), currency, DateTime.UtcNow))?.Rate;

    private Task<WarrantyLaborRate?> GetCurrentLaborRateAsync(string currency) =>
        WarrantyLaborRateRepository.CurrentAsync(this.db.Set<WarrantyLaborRate>(), currency, DateTime.UtcNow);

    /// <summary>
    /// The currency, rate and labor rate of a saved claim, or of a claim the current user is about to create
    /// (<paramref name="claimID"/> null), with <paramref name="requestedRate"/> applied when the user may set
    /// it. Also returns the branch, for the part price lookup. The claim form reads this to show what a save
    /// would store.
    /// </summary>
    public async Task<(WarrantyClaimCurrencyDTO Currency, long? CompanyBranchID)> GetClaimCurrencyAsync(long? claimID, decimal? requestedRate, string? franchise)
    {
        var claim = claimID is null ? null : await this.FindAsync(claimID.Value);

        var companyBranchID = claim is null ? this.identityClaimProvider.GetCompanyBranchID() : claim.CompanyBranchID;

        var currency = await this.warrantyClaimService.ResolveCurrencyAsync(
            claim, companyBranchID, franchise ?? claim?.Franchise, requestedRate, canSetRate: isDistributor, this.GetCurrentCurrencyRateAsync, this.GetCurrentLaborRateAsync);

        // Distributor-only, as the claim view keeps it (ViewAsync).
        if (!isDistributor)
            currency.LaborRateDistributor = null;

        return (currency, companyBranchID);
    }

    /// <summary>The currency and rate a claim drafted for this branch will get, for pricing its parts before it is saved.</summary>
    public Task<WarrantyClaimCurrencyDTO> GetDraftCurrencyAsync(long companyBranchID, string? franchise) =>
        this.warrantyClaimService.ResolveCurrencyAsync(
            stored: null, companyBranchID, franchise, requestedRate: null, canSetRate: false, this.GetCurrentCurrencyRateAsync, this.GetCurrentLaborRateAsync);

    public void GenerateCSVEntries(WarrantyClaim entity)
    {
        this.warrantyClaimService.GenerateCSV(entity);
    }

    // The frx source is the embedded default or the consumer override; the company info
    // (ICompanyInfoProvider), the date formatter (IPrintoutDateFormatter) and the distributor code
    // (WarrantyClaimsDataOptions) come from the consumer.
    public override async Task<Stream> PrintAsync(string id)
    {
        var companyInfoProvider = PrintingServices.GetRequiredCompanyInfoProvider(this.db);
        var printOutDateFormatter = PrintingServices.GetPrintoutDateFormatter(this.db);
        var hashIdService = PrintingServices.GetRequiredService<IHashIdService>(this.db,
            "Printing requires ShiftSoftware.ShiftEntity.Core.IHashIdService (registered by AddShiftEntityWeb).");

        var longId = hashIdService.Decode<WarrantyClaimDTO>(id);

        var claim = (await FindAsync(longId, asOf: null, disableGlobalFilters: true, disableDefaultDataLevelAccess: true))!;

        var distributorInfo = await companyInfoProvider.GetDistributorAsync("en");

        var dataOptions = PrintingServices.GetService<WarrantyClaimsDataOptions>(this.db);

        return await new FastReportBuilder()
            .AddFastReportFile(WarrantyClaimsReports.WarrantyClaim(PrintingServices.GetService<WarrantyClaimsReportOverrides>(this.db)))
            .AddDataObject("C", new
            {
                // WarrantyClaim.frx binds [C.DistCode]: the host's distributor code
                // (WarrantyClaimsApiOptions.DistributorCode).
                DistCode = dataOptions?.DistributorCode,
                claim.InvoiceNo,
                // Pinned: the embedded WarrantyClaim.frx binds [C.TWCNo]; the entity property
                // renamed to ClaimNumber (Phase 3) but the frx-facing member name must not change.
                TWCNo = claim.ClaimNumber,
                claim.DealerCode,
                claim.DealerClaimNo,
                DateOfReceipt = printOutDateFormatter.GetFormattedDate(claim.DateOfReceipt),
                claim.ProcessFlg,
                claim.WarrantyType,
                claim.Franchise,
                AcInstallDate = printOutDateFormatter.GetFormattedDate(claim.AcInstallDate),
                AcInstallKm = string.Format("{0:#,0}", claim.AcInstallKm),
                claim.ACPreviousRepairOrderNo,
                claim.AP1,
                claim.AP2,
                claim.AP3,
                claim.AP4,
                claim.AP5,
                NV = claim.NV ? "YES" : "",
                claim.VIN_WMI,
                claim.VIN_VDS,
                claim.VIN_CD,
                claim.VIN_VIS,
                DeliveryDate = claim.PreDelivery ? "" : printOutDateFormatter.GetFormattedDate(claim.DeliveryDate),
                RepairDate = printOutDateFormatter.GetFormattedDate(claim.RepairDate),
                Odometer = string.Format("{0:#,0}", claim.Odometer),
                claim.KMFlg,
                claim.RepairOrderNo,
                claim.DataID,
            })
            .AddDataList("Labor", "DataLabor", claim.WarrantyClaimLaborLines.Select(x => new
            {
                x.PayCode,
                MainOperation = x.MainOperation ? "YES" : "",
                x.OperationNumber,
                x.Hour,
                Amount = claim.LaborRate * x.Hour,
            }).ToList<object>())
            .AddDataObject("C2", new
            {
                claim.LaborRate,
                claim.HourTotal,
                claim.LaborTotalAmount,
            })
            .AddDataList("Sublet", "DataSublet", claim.WarrantyClaimSubletLines.Select(x => new
            {
                x.PayCode,
                x.InvoiceNo,
                x.Description,
                x.SubletType,
                x.Amount
            }).ToList<object>())
            .AddDataObject("C3", new
            {
                claim.SubletTotalAmount,
                claim.SubletDescription,
                claim.T1,
                claim.T2,
                claim.T3_1,
                claim.T3_2,
                claim.T3_3,
                claim.T3_4,
                claim.T3_5,
                claim.T3_6,
                claim.T3_7,
                claim.Condition,
                claim.Cause,
                claim.Remedy,
            })
            .AddDataList("Part", "DataPart", claim.WarrantyClaimPartLines.Select(x => new
            {
                x.PayCode,
                OFP = x.OFP ? "YES" : "",
                x.LocalF,
                x.PartNumber,
                x.PartDescription,
                x.Qty,
                x.Price,
            }).ToList<object>())
            .AddDataObject("C4", new
            {
                claim.PartsTotalAmount,
                claim.TotalClaimAmount,
                ProcessDate = printOutDateFormatter.GetFormattedDate(claim.ProcessDate),
                claim.LaborAdjustment,
                claim.SubletAdjustment,
                claim.PartsAdjustment,
                claim.DealerComments,
            })
            .GetPDFStream(report =>
            {
                (report.FindObject("TextTitle") as FastReport.TextObject)!.Text =
                (report.FindObject("TextTitle2") as FastReport.TextObject)!.Text =
                distributorInfo.Name;
                (report.FindObject("PictureLogo") as FastReport.PictureObject)!.ImageLocation =
                (report.FindObject("PictureLogo2") as FastReport.PictureObject)!.ImageLocation =
                distributorInfo.Logo;

                report.UseClaimCurrency(claim.Currency);
            });
    }

    public async Task UpdateClaimStatusAsync(List<WarrantyClaim> items, UpdateStatusActionTypes actionType, string? inputText)
    {
        ClaimActionAccess.RequireAllowed(actionType, this.isDistributor);

        if (actionType == UpdateStatusActionTypes.SubmitToDistributor)
            EnsureDraftsAreComplete(items);

        this.sharedClaimService.UpdateClaimStatus(
            items.Select(x => (IClaim)x).ToList(),
            actionType, inputText
        );

        //Simple Manufacturer Payment. Without Settlement CSV Upload
        if (actionType == UpdateStatusActionTypes.ManufacturerPaid)
        {
            foreach (var claim in items)
            {
                claim.ManufacturerSettledLaborTotalAmountJPY = claim.LaborTotalAmountDistributorJPY;
                claim.ManufacturerSettledSubletTotalAmountJPY = claim.SubletTotalAmountDistributorJPY;
                claim.ManufacturerSettledPartsTotalAmountJPY = claim.PartsTotalAmountDistributorJPY;

                warrantyClaimService.UpdateManufacturerAmounts(claim);
            }
        }

        WarrantyClaimHistory.Instance.Record(this.db, inputText);

        await this.SaveChangesAsync();
    }

    /// <summary>One of the form's actions on one claim. <paramref name="comment"/> goes on its history line.</summary>
    public async Task<WarrantyClaim> ApplyActionAsync(long id, UpdateStatusActionTypes actionType, string? comment)
    {
        ClaimActionAccess.RequireAllowed(actionType, this.isDistributor);

        var claim = await this.FindForActionAsync(id);

        await this.UpdateClaimStatusAsync([claim], actionType, comment);

        return claim;
    }

    /// <summary>Adds a history line that moves nothing.</summary>
    public async Task<WarrantyClaim> AddNoteAsync(long id, string? comment)
    {
        var claim = await this.FindForActionAsync(id);

        if (!WarrantyClaimAccess.CanAddNote(claim.ClaimStatus, this.isDistributor))
            throw new ShiftEntityException(
                new Message("Operation Prevented", "You can not add a note to this claim any more."),
                httpStatusCode: (int)System.Net.HttpStatusCode.Forbidden);

        WarrantyClaimHistory.Instance.AddNote(this.db, claim, comment);

        await this.SaveChangesAsync();

        return claim;
    }

    private async Task<WarrantyClaim> FindForActionAsync(long id)
    {
        var claim = await this.FindAsync(id);

        return claim is null || claim.IsDeleted
            ? throw new ShiftEntityException(new Message("Not Found", "This claim does not exist."), httpStatusCode: (int)System.Net.HttpStatusCode.NotFound)
            : claim;
    }

    /// <summary>
    /// A drafted claim is saved with only what another system knew, and submitting from the claim list does not
    /// go through the form. So it is submitted only after a save from the form has completed it. The flag says
    /// so; the form says what is missing.
    /// </summary>
    private static void EnsureDraftsAreComplete(List<WarrantyClaim> items)
    {
        var incomplete = items.Where(x => x.NeedsCompletion).Select(x => new Message($"Claim #{x.ClaimNumber}", "Not completed yet.")).ToList();

        if (incomplete.Count > 0)
            throw new ShiftEntityException(new Message(
                "Complete the drafted claims first",
                "These claims were drafted for you and are not complete yet. Open each one, complete it and save it, then submit.",
                incomplete));
    }

    /// <summary>
    /// Distributor-only correction tool: reads the VIN of the selected claim(s) and applies <paramref name="newDate"/>
    /// to every claim for that VIN (including verified ones), so a wrongly-locked Delivery Date can be fixed.
    /// Requires the selection to resolve to a single VIN. Returns the number of claims actually changed.
    /// </summary>
    public async Task<int> OverrideDeliveryDateAsync(List<WarrantyClaim> selectedClaims, DateTime newDate)
    {
        if (!this.isDistributor)
            throw new ShiftEntityException(
                new Message("Operation Prevented", "You are not authorized to update Delivery Dates."),
                httpStatusCode: (int)System.Net.HttpStatusCode.Forbidden);

        var vins = selectedClaims
            .Select(x => x.VIN)
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct()
            .ToList();

        if (vins.Count == 0)
            throw new ShiftEntityException(new Message("Operation Prevented", "No VIN found in the selected claim(s)."));

        if (vins.Count > 1)
            throw new ShiftEntityException(new Message(
                "Operation Prevented",
                $"The selected claims span {vins.Count} different VINs. Select claims for a single VIN."));

        var affected = await this.deliveryDateService.OverrideDeliveryDateForVinAsync(vins[0], newDate);

        if (affected > 0)
            await this.SaveChangesAsync();

        return affected;
    }

    /// <summary>
    /// Mutates the claims (rates -> amounts, InvoiceNo, ManufacturerStatus=Exported) and returns the
    /// manufacturer CSV stream. Virtual and Setting-free: the consumer's derived repository wraps this to also
    /// upsert its warranty-rates Setting entity before delegating here.
    /// </summary>
    public virtual async Task<Stream> ExportManufacturerCSV(string invoice, WarrantyRatesDTO warrantyRates, List<WarrantyClaim> claims)
    {
        var subErrors = new List<Message>();

        foreach (var item in claims)
        {
            if (item.ManufacturerStatus == WarrantyManufacturerClaimStatus.Paid)
            {
                subErrors.Add(new Message($"Claim #{item.ClaimNumber}", $"has [{WarrantyManufacturerClaimStatus.Paid.Describe()}] status and can not be exported."));
            }

            this.warrantyClaimService.UpdateAmounts(warrantyRates!, item);

            item.InvoiceNo = invoice;

            item.ManufacturerStatus = WarrantyManufacturerClaimStatus.Exported;
        }

        if (subErrors.Count > 0)
        {
            var errorLimit = 10;

            if (subErrors.Count > errorLimit)
            {
                var remainingErrorCountAfterTakingErrorLimit = subErrors.Count - errorLimit;

                subErrors = subErrors.Take(errorLimit).ToList();

                subErrors.Add(new Message($"+{remainingErrorCountAfterTakingErrorLimit} more claims".ToString(), $"omitted in this warning dialog"));
            }

            throw new ShiftEntityException(
                new Message(
                    "Error",
                    "",
                    subErrors
                ));
        }

        return await this.warrantyClaimService.ExportCSVAsync(claims);
    }

    public void UpdateAmounts(WarrantyRatesDTO warrantyRates, WarrantyClaim claim)
    {
        this.warrantyClaimService.UpdateAmounts(warrantyRates, claim);
    }

    // Method-name typo kept: the module controller already routes print-invoice through it.
    public virtual async Task<Stream> PrintManuufacturerInvoiceAsync(string id)
    {
        var companyInfoProvider = PrintingServices.GetRequiredCompanyInfoProvider(this.db);
        var printOutDateFormatter = PrintingServices.GetPrintoutDateFormatter(this.db);

        var distributorInfo = await companyInfoProvider.GetDistributorAsync("en");

        var manufacturerInfo = await companyInfoProvider.GetManufacturerAsync("en");

        var no = 1;

        var claims = await this.db.Set<WarrantyClaim>()
            .Where(x => !x.IsDeleted)
            .Where(x => x.InvoiceNo == id)
            .ToListAsync();

        return await new FastReportBuilder()
            .AddFastReportFile(WarrantyClaimsReports.ManufacturerWarrantyInvoice(PrintingServices.GetService<WarrantyClaimsReportOverrides>(this.db)))
            .AddDataObject("Header", new
            {
                InvoiceNumber = id,
                DisplayDistributorCertificateNo = id,
                Manufacturer = manufacturerInfo.Name,
                Distributor = distributorInfo.Name,
                StartDate = printOutDateFormatter.GetFormattedDate(DateTime.Now),
                EndDate = printOutDateFormatter.GetFormattedDate(DateTime.Now),
                InvoiceDate = printOutDateFormatter.GetFormattedDate(DateTime.Now),
            })
            .AddDataList("Table", "DataClaims", claims.OrderBy(x => x.ID).Select(x => new
            {
                No = no++,
                // Pinned: the embedded ManufacturerWarrantyInvoice.frx binds [Table.TWCNo].
                TWCNo = x.ClaimNumber,
                Franchise = x.Franchise.Substring(0, 1),
                RepairDate = printOutDateFormatter.GetFormattedDate(x.RepairDate),
                VIN = x.VIN,
                Labor = (x.LaborTotalAmountDistributorJPY).ToJPYCurrencyFormat(),
                Sublet = (x.SubletTotalAmountDistributorJPY).ToJPYCurrencyFormat(),
                Parts = (x.PartsTotalAmountDistributorJPY).ToJPYCurrencyFormat(),
                Amount = x.TotalClaimAmountDistributorJPY.ToJPYCurrencyFormat(),
            }).ToList<object>())
            .AddDataObject("Footer", new
            {
                Labor = claims.Sum(x => x.LaborTotalAmountDistributorJPY).ToJPYCurrencyFormat(),
                Sublet = claims.Sum(x => x.SubletTotalAmountDistributorJPY).ToJPYCurrencyFormat(),
                Parts = claims.Sum(x => x.PartsTotalAmountDistributorJPY).ToJPYCurrencyFormat(),
                Total = claims.Sum(x => x.TotalClaimAmountDistributorJPY).ToJPYCurrencyFormat(),
            })
            .GetPDFStream(report =>
            {
                (report.FindObject("TextTitle") as FastReport.TextObject)!.Text = distributorInfo.Name;
                (report.FindObject("PictureLogo") as FastReport.PictureObject)!.ImageLocation = distributorInfo.Logo;
                (report.FindObject("TextFooterAddress") as FastReport.TextObject)!.Text = distributorInfo.Address;
                (report.FindObject("TextFooterContactDetails") as FastReport.TextObject)!.Text = $"{distributorInfo.Phone}\r\n{distributorInfo.Website}";
            });
    }
}
