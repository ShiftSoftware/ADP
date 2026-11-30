using ShiftSoftware.ADP.Lookup.Services.DTOsAndModels.Part;
using ShiftSoftware.ADP.Lookup.Services.DTOsAndModels.VehicleLookup;
using ShiftSoftware.ADP.Lookup.Services.Enums;
using ShiftSoftware.ADP.Lookup.Services.Milestones;
using ShiftSoftware.ADP.Models;
using ShiftSoftware.ADP.Models.Enums;
using ShiftSoftware.ADP.Models.Service;
using ShiftSoftware.ADP.Models.Vehicle;
using ShiftSoftware.ShiftEntity.Model.Dtos;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace ShiftSoftware.ADP.Lookup.Services;

/// <summary>
/// The main configuration class for the lookup services.
/// Contains resolver delegates for resolving images, names, and prices; feature flags; warranty settings; and storage options.
/// </summary>
[Docable]
public class LookupOptions
{
    /// <summary>
    /// Optional host classification from the already-loaded aggregate. Called once per vehicle
    /// evaluation, shared by all items and the response. Unconfigured hosts perform no classification.
    /// Codes match exactly and case-sensitively; labels never grant eligibility.
    /// </summary>
    public Func<VehicleClassificationContext, IReadOnlyList<VehicleClassificationDTO>>? VehicleClassificationResolver { get; set; }

    /// <summary>Optional historical visit policy. Unconfigured hosts retain strict catalog evaluation.</summary>
    public ServiceRewardToleranceOptions? ServiceRewardTolerance { get; set; }

    /// <summary>Resolver delegate that converts a multilingual image dictionary to a resolved image URL for service items.</summary>
    public Func<LookupOptionResolverModel<Dictionary<string,string>>, ValueTask<string?>>? ServiceItemImageUrlResolver { get; set; }
    /// <summary>A dictionary mapping brand IDs to their standard warranty period in years.</summary>
    public Dictionary<long?, int> BrandStandardWarrantyPeriodsInYears { get; set; } = new Dictionary<long?, int>();
    /// <summary>
    /// Configured extended-warranty definitions evaluated against vehicle lookup data. Each
    /// definition uses the same declarative condition contract as service-item eligibility.
    /// Empty by default, preserving existing host behaviour until explicitly configured.
    /// </summary>
    public List<ExtendedWarrantyDefinitionModel> ExtendedWarrantyDefinitions { get; set; } = new();
    /// <summary>
    /// Per-VIN validity overrides supplied by the host's own configuration instead of a stored,
    /// replicated record — the same <see cref="FreeServiceItemValidityOverrideModel"/> the storage
    /// layer serves, for a deployment that needs the lever for a handful of vehicles and does not want
    /// a per-VIN store standing behind it.
    /// <para>
    /// Merged with whatever the storage layer loaded for the vehicle. Matched on VIN case-insensitively
    /// after trimming, because these are hand-entered rather than synced, and a lower-cased VIN silently
    /// doing nothing is the wrong failure for a lever reached for in a hurry. A stored record for the
    /// same VIN and item outranks a configured one, so revoking the stored record never falls back to a
    /// configured entry nobody remembers deploying.
    /// </para>
    /// Empty by default, preserving existing host behaviour until explicitly configured.
    /// </summary>
    public List<FreeServiceItemValidityOverrideModel> FreeServiceItemValidityOverrides { get; set; } = new();
    /// <summary>Resolver delegate that converts a paint thickness image path to a full URL.</summary>
    public Func<LookupOptionResolverModel<string>,ValueTask<string?>>? PaintThickneesImageUrlResolver { get; set; }
    /// <summary>
    /// Resolver delegate that derives the Paint Thickness Certificate's serial number from the chosen
    /// inspection's <c>id</c>. Must be deterministic — the same inspection should always produce the same
    /// serial so re-printed certificates match. When unset, <c>PaintThicknessCertificateModel.SerialNumber</c>
    /// is <c>null</c>.
    /// </summary>
    public Func<LookupOptionResolverModel<string>, ValueTask<string?>>? PaintThicknessCertificateSerialNumberResolver { get; set; }
    /// <summary>
    /// Resolver delegate that generates the Paint Thickness Certificate's signed public URLs for a
    /// VIN — one entry per print language the host supports (the host owns the certificate
    /// templates, so it declares the supported set by what it returns here; list order is display
    /// order). The same kind of links the printed certificate's QR carries. Invoked only when the
    /// certificate is available and the request opted in via
    /// <see cref="VehicleLookupRequestOptions.GeneratePaintThicknessCertificateUrls"/>. Receives the
    /// VIN as the value and the request's language code. When unset,
    /// <c>VehicleLookupDTO.PaintThicknessCertificateUrls</c> stays null.
    /// </summary>
    public Func<LookupOptionResolverModel<string>, ValueTask<List<PaintThicknessCertificateUrlDTO>?>>? PaintThicknessCertificateUrlsResolver { get; set; }
    /// <summary>Resolver delegate that converts an accessory image path to a full URL.</summary>
    public Func<LookupOptionResolverModel<string>, ValueTask<string?>>? AccessoryImageUrlResolver { get; set; }
    /// <summary>Resolver delegate that resolves company logo images.</summary>
    public Func<LookupOptionResolverModel<List<ShiftFileDTO>?>, ValueTask<List<ShiftFileDTO>?>>? CompanyLogoImageResolver { get; set; }
    /// <summary>Resolver delegate that resolves a part location identifier to a human-readable name.</summary>
    public Func<LookupOptionResolverModel<PartLocationNameResolverModel>, ValueTask<string?>>? PartLocationNameResolver { get; set; }
    /// <summary>Resolver delegate that resolves a country ID to its name.</summary>
    public Func<LookupOptionResolverModel<long?>, ValueTask<string?>>? CountryNameResolver { get; set; }
    /// <summary>Resolver delegate that resolves a brand ID to its name. Used by the diagnostic trace renderer; not required for normal lookups.</summary>
    public Func<LookupOptionResolverModel<long?>, ValueTask<string?>>? BrandNameResolver { get; set; }
    /// <summary>Resolver delegate that resolves a region ID to its name.</summary>
    public Func<LookupOptionResolverModel<long?>, ValueTask<string?>>? RegionNameResolver { get; set; }
    /// <summary>Resolver delegate that resolves a city ID to its name.</summary>
    public Func<LookupOptionResolverModel<long?>, ValueTask<string?>>? CityNameResolver { get; set; }
    /// <summary>Resolver delegate that resolves a company branch ID to the city ID the branch belongs to.</summary>
    public Func<LookupOptionResolverModel<long?>, ValueTask<long?>>? CityFromBranchIDResolver { get; set; }
    /// <summary>Resolver delegate that resolves a company ID to its name.</summary>
    public Func<LookupOptionResolverModel<long?>, ValueTask<string?>>? CompanyNameResolver { get; set; }
    /// <summary>Resolver delegate that resolves a company branch ID to its name.</summary>
    public Func<LookupOptionResolverModel<long?>, ValueTask<string?>>? CompanyBranchNameResolver { get; set; }
    /// <summary>Resolver delegate that resolves a company ID to its logo URL.</summary>
    public Func<LookupOptionResolverModel<long?>, ValueTask<string?>>? CompanyLogoResolver { get; set; }
    /// <summary>
    /// Resolver delegate that supplies an extended-warranty coverage's display name.
    /// <para>Called only for coverages that do not already carry one: a configured
    /// <see cref="ShiftSoftware.ADP.Models.Vehicle.ExtendedWarrantyDefinitionModel.Name"/> always wins. In
    /// practice this covers the <b>persisted</b> entries, whose stored model has no name field at all — the
    /// host is the only party that knows what its purchased coverages are called, so it names them here
    /// rather than the identifier leaking onto the screen.</para>
    /// <para>Receives the coverage as built so far (identifier, provider, dates) and returns null to leave it
    /// unnamed, in which case the consumer falls back to its own generic wording. Invoked once per unnamed
    /// coverage.</para>
    /// </summary>
    public Func<LookupOptionResolverModel<VehicleExtendedWarrantyDTO>, ValueTask<string?>>? ExtendedWarrantyNameResolver { get; set; }
    /// <summary>Resolver delegate that processes and returns part pricing (distributor purchase price and per-region prices).</summary>
    public Func<LookupOptionResolverModel<PartLookupPriceResoulverModel>, ValueTask<(decimal? distributorPurchasePrice, IEnumerable<PartPriceDTO> prices)>>? PartLookupPriceResolver { get; set; }
    /// <summary>Resolver delegate that processes and returns part stock availability data.</summary>
    public Func<LookupOptionResolverModel<IEnumerable<StockPartDTO>>, ValueTask<IEnumerable<StockPartDTO>>>? PartLookupStocksResolver { get; set; }
    /// <summary>
    /// Master on/off switch for SSC (safety recall) part stock-availability enrichment. Defaults to <c>false</c>
    /// (off): even when <see cref="SSCPartStockScopeResolver"/> is wired, no stock is read and every
    /// <see cref="ShiftSoftware.ADP.Lookup.Services.DTOsAndModels.VehicleLookup.SSCPartDTO.IsAvailable"/> is left
    /// <c>null</c> — the UI renders a neutral "not checked" chip. Set to <c>true</c> to turn the feature on for a
    /// deployment once its stock-scope mapping is confirmed. This lets the resolver ship wired but dormant, so the
    /// NuGet can be deployed and hosts upgraded without changing behaviour until a host opts in.
    /// </summary>
    public bool EnableSSCPartAvailability { get; set; }
    /// <summary>
    /// Resolves the stock <see cref="ShiftSoftware.ADP.Models.Part.StockPartModel.Location"/> key(s) whose
    /// inventory counts as "in stock" for the current requester when checking SSC (safety recall) part
    /// availability. This is a deployment-specific, logic-free identity→scope mapping and the ONLY host
    /// responsibility for SSC part availability: e.g. a region-keyed deployment returns the requester's region
    /// key (its stock rows carry <c>Location = the region key</c>); a warehouse-keyed one returns the
    /// requester's warehouse / business-unit <c>Location</c>(s). The resolver must perform NO stock query and NO
    /// availability math — ADP owns those decisions (see the SSC part-availability enricher). Return
    /// <c>null</c> or an empty collection for requesters who should not see stock availability (anonymous, bulk
    /// and reporting callers); their SSC parts are left unchecked (<c>IsAvailable = null</c>) and no stock read
    /// runs. Obtain the current requester's region/branch from <see cref="LookupOptionResolverModel{T}.Services"/>.
    /// </summary>
    public Func<LookupOptionResolverModel<SSCPartAvailabilityScopeRequest>, ValueTask<IReadOnlyCollection<string>?>>? SSCPartStockScopeResolver { get; set; }
    /// <summary>
    /// Optional map from a part number in its standard / manufacturer form (as it appears on an SSC recall, e.g.
    /// <c>04007-07212</c>) to the exact key used to store that part in this deployment's Cosmos Parts container,
    /// so SSC part availability can be matched against stock. Deployments whose stored key differs from the
    /// manufacturer form must set this — e.g. a deployment that stores parts T-prefixed and dash-stripped maps
    /// (<c>04007-07212</c> → <c>T0400707212</c>); one that keeps the hyphen maps (<c>04007-07212</c> →
    /// <c>04007-07212</c>). When unset, ADP applies a neutral default (dashes removed, upper-cased). Must be a
    /// pure, deterministic function; ADP calls it once per distinct SSC part number.
    /// </summary>
    public Func<string, string>? PartNumberStorageKeyResolver { get; set; }
    /// <summary>
    /// Groups of labor operation codes that dealer systems use interchangeably for the same SSC (safety recall)
    /// work. The SSC feed lists one operation code per campaign, but a dealer may book the same repair under a
    /// sibling code (a revision suffix, a superseded number), and without this the repair goes unrecognised —
    /// the recall shows as still open on a vehicle that was fixed. Each inner list is one set of equivalent
    /// codes; the campaign may list any of them and a warranty claim or service-history line carrying any other
    /// member of the same set counts as that campaign's repair. Groups that share a code are merged.
    /// <para>Codes are matched trimmed and case-insensitively. The groups are deliberately not scoped to a
    /// campaign: a code belongs to exactly one campaign family in practice, and the campaign codes themselves
    /// are the least reliable key in hand-maintained data. Keep this list in the host's configuration; it is
    /// deployment-specific data, not platform behaviour. Empty by default, which changes nothing.</para>
    /// </summary>
    public List<List<string>> SSCInterchangeableLaborCodeGroups { get; set; } = new();
    /// <summary>
    /// The warranty claim statuses that count as evidence an SSC (safety recall) repair was carried out. A claim
    /// that references the campaign — by campaign code in the distributor comment or by labor code — marks the
    /// recall repaired only when its <see cref="ClaimStatus"/> is in this list.
    /// <para>Defaults to <c>Accepted</c>, <c>Certified</c> and <c>Invoiced</c>. A deployment whose distributor
    /// treats a submitted claim as proof of the repair adds <c>PendingProcess</c> so the recall closes as soon as
    /// the dealer claims it, rather than once the claim is accepted. An empty list means no warranty claim is
    /// repair evidence.</para>
    /// </summary>
    public List<ClaimStatus> SSCQualifyingWarrantyClaimStatuses { get; set; } = [.. DefaultSSCQualifyingWarrantyClaimStatuses];
    /// <summary>The default for <see cref="SSCQualifyingWarrantyClaimStatuses"/>.</summary>
    public static IReadOnlyList<ClaimStatus> DefaultSSCQualifyingWarrantyClaimStatuses { get; } =
        [ClaimStatus.Accepted, ClaimStatus.Certified, ClaimStatus.Invoiced];
    /// <summary>
    /// Decides whether a service-history labor line is finished work, so that it can prove an SSC (safety recall)
    /// repair. A line that carries one of the campaign's labor codes marks the recall repaired only when this
    /// returns true.
    /// <para>Dealer systems mark finished work in different ways. Some set an invoice status on the line. Others
    /// close the work order and leave the invoice status empty. The default, <see cref="DefaultSSCQualifyingLaborLine"/>,
    /// accepts invoice status <c>X</c> or order status <c>C</c>. A deployment whose dealer system marks finished work in another
    /// way sets its own rule here, for example on the order status. The rule must depend on the line only: it is
    /// called for every line that carries a campaign's labor code.</para>
    /// </summary>
    public Func<OrderLaborLineModel, bool> SSCQualifyingLaborLine { get; set; } = DefaultSSCQualifyingLaborLine;
    /// <summary>
    /// The default for <see cref="SSCQualifyingLaborLine"/>: the line's invoice status is <c>X</c> or its order status
    /// is <c>C</c>. This is the Autoline rule (InvoiceState <c>X</c> or LoadStatus <c>C</c>) the platform started from;
    /// invoice status <c>C</c> on its own is not finished work.
    /// </summary>
    public static Func<OrderLaborLineModel, bool> DefaultSSCQualifyingLaborLine { get; } =
        line => line?.InvoiceStatus?.Trim() is "X" || line?.OrderStatus?.Trim() is "C";
    /// <summary>
    /// When true, repair evidence decides an SSC (safety recall) before the SSC record's own repair date. The order
    /// is then: a qualifying warranty claim, a qualifying service-history labor line, and the record's date only
    /// when neither exists. When false (the default), the record's own repair date comes first.
    /// <para>Use it where SSC records were marked repaired by hand before the repair evidence was available. The
    /// evidence then gives the repair its date, its dealer and its branch wherever it exists, and a record without
    /// evidence still counts as repaired.</para>
    /// </summary>
    public bool PreferSSCRepairEvidenceOverRecordDate { get; set; }
    /// <summary>Whether to include free service items that have not yet been activated (e.g., awaiting warranty activation).</summary>
    public bool IncludeInactivatedFreeServiceItems { get; set; }
    /// <summary>
    /// When enabled, a service item stays claimable through the whole of its expiry date — until
    /// <c>23:59:59.9999999</c> UTC — instead of expiring the moment that date begins.
    /// <para>Expiry is a calendar date everywhere it is produced: <c>FixedDateRange</c> items take
    /// <c>ValidTo</c> straight off the catalog, and <c>RelativeToActivation</c> items derive theirs by adding
    /// the configured interval to the free-service start date — both land on midnight. The status check
    /// compares that instant against "now", so by default an item labelled <c>expires 2028-01-15</c> is
    /// already <c>Expired</c> at <c>2028-01-15 00:00 UTC</c> and can never be claimed on the date shown for
    /// it. Enable this to make the date shown the last claimable day rather than the first expired one.</para>
    /// <para>Only the expired/pending verdict moves — <c>ExpiresAt</c> itself is left untouched, so the
    /// serialized date, the claim signature and the sequential-item chain (each item activating when the
    /// previous one expires) are all unchanged.</para>
    /// <para>Defaults to <c>false</c> so existing hosts keep their current behaviour until they opt in.
    /// Leave it off in deployments that use sub-day <c>ActiveFor</c> durations (Seconds/Minutes/Hours):
    /// it rounds those out to the end of the day.</para>
    /// </summary>
    public bool TreatServiceItemExpiryAsEndOfDay { get; set; }
    /// <summary>
    /// When enabled, warranty activation is only offered to a requester whose company has a vehicle entry for the
    /// vehicle (i.e. it has been allocated/shipped/delivered to them). When activation is due but the vehicle is not
    /// allocated to the requesting company, <c>VehicleWarrantyDTO.ActivationStatus</c> becomes <c>BlockedNotAllocated</c>
    /// instead of <c>Required</c>. Requires the caller to supply <c>VehicleLookupRequestOptions.RequestingCompanyID</c>;
    /// with no requesting company the activation affordance is suppressed. Layered on top of
    /// <see cref="IncludeInactivatedFreeServiceItems"/>; defaults to false.
    /// </summary>
    public bool RequireAllocationForActivation { get; set; }
    /// <summary>Whether the warranty start date should default to the invoice date when no explicit activation date is set. Defaults to true.</summary>
    public bool WarrantyStartDateDefaultsToInvoiceDate { get; set; } = true;
    /// <summary>
    /// The Identity <c>CompanyID</c> of the distributor company. A VIN can have multiple <c>VehicleEntries</c> —
    /// one for the distributor and one (or more) for the selling dealer(s) — and the dealer's sale invoice date
    /// is later than the distributor's. Distributor-scoped logic such as the Paint Thickness Certificate anchors
    /// on the distributor's invoice date, so it selects the entry whose <c>CompanyID</c> equals this value.
    /// <b>Required</b> for the Paint Thickness Certificate: if this is unset, or the VIN has no invoiced entry for
    /// this company, no certificate is produced — it never falls back to a dealer's invoice.
    /// <para>This company also normally never makes the end-customer sale (it ships the vehicle to a dealer), so its
    /// entries are excluded from end-customer-sale resolution alongside <see cref="IntermediaryCompanyIDs"/> — unless
    /// an individual entry is marked as a direct sale to a customer. See <see cref="IsEndCustomerSale"/>.</para>
    /// </summary>
    public long? DistributorCompanyID { get; set; }
    /// <summary>
    /// The Identity <c>CompanyID</c>s of any intermediary companies (e.g. a regional importer that sits between
    /// the distributor and the dealer). A VIN can pass through more than one, so this is a list. Like the
    /// distributor, an intermediary normally only moves the vehicle toward the dealer, so its <c>VehicleEntry</c>
    /// must not anchor warranty/free-service dates or service-item eligibility — unless that entry is marked as a
    /// direct sale to a customer. See <see cref="IsEndCustomerSale"/>. Defaults to empty (no intermediaries).
    /// </summary>
    public List<long> IntermediaryCompanyIDs { get; set; } = new();

    /// <summary>
    /// The Identity <c>CompanyID</c> of the company that stands behind <b>persisted</b> extended-warranty
    /// coverages, when the stored entry's own company is the one that recorded the sale rather than the one
    /// providing the cover.
    /// <para>A persisted entry carries the <c>CompanyID</c> of whichever company stored the row — typically the
    /// selling dealer. Where a deployment runs extended warranty as a single programme, that dealer is not the
    /// provider, and reporting it names the wrong party on the coverage. Set this and every persisted coverage
    /// reports it instead; <see cref="CompanyNameResolver"/> and <see cref="CompanyLogoResolver"/> then supply
    /// the name and logo as they do for any other company.</para>
    /// <para>Leave null (the default) to keep reporting each entry's own company. Configured definitions are
    /// unaffected either way — they carry their own
    /// <see cref="ShiftSoftware.ADP.Models.Vehicle.ExtendedWarrantyDefinitionModel.ProviderCompanyID"/>, falling
    /// back to <see cref="DistributorCompanyID"/>.</para>
    /// </summary>
    public long? ExtendedWarrantyProviderCompanyID { get; set; }

    /// <summary>
    /// Per company, the <c>AccountNumber</c>(s) that mark a <c>VehicleEntry</c> as a <b>direct sale to an end
    /// customer</b> even though that company is a supply-chain company. Today this is how a distributor selling
    /// straight to a customer, instead of shipping to a dealer, is recognised — see <see cref="IsEndCustomerSale"/>.
    /// <para>Keyed by Identity <c>CompanyID</c> because an account number is only meaningful within the company
    /// that issued it: the same number can be used by another company for an entirely unrelated purpose, so a
    /// match counts only for the company it is configured under.</para>
    /// <para>Deployment-specific and supplied by the host; empty by default, so deployments where supply-chain
    /// companies never sell direct are unaffected. Account numbers are matched with each supplied set's own
    /// comparer — build them with <see cref="StringComparer.OrdinalIgnoreCase"/> for case-insensitive
    /// matching.</para>
    /// </summary>
    public Dictionary<long, HashSet<string>> DirectEndCustomerSaleAccountNumbersByCompany { get; set; } = new();

    /// <summary>
    /// Whether <paramref name="entry"/> is a sale to an end customer. This is the single classification the vehicle
    /// lookup anchors on: warranty activation, free-service start, service-item eligibility and the reported sale
    /// must all rest on an end-customer sale, never on a supply-chain movement.
    /// <para>Two layers decide it:</para>
    /// <list type="number">
    /// <item><b>Company</b> — the <see cref="DistributorCompanyID">distributor</see> and any
    /// <see cref="IntermediaryCompanyIDs">intermediary</see> only move the vehicle toward the dealer, so their
    /// entries are supply-chain movements. Every other company — including a null/unknown one — sells to end
    /// customers, so deployments with neither configured behave exactly as they did before either was introduced.</item>
    /// <item><b>Entry</b> — an individual entry can still be marked as a direct sale to an end customer by its
    /// <c>AccountNumber</c>, matched against
    /// <see cref="DirectEndCustomerSaleAccountNumbersByCompany"/> for its own company. This overrides the company
    /// layer, which is how a supply-chain company's own sale straight to a customer is recognised.</item>
    /// </list>
    /// <para><c>ItemStatus</c> is deliberately not consulted. Status handling is expected to become a broader,
    /// per-company/per-deployment concern covering all vehicle entries rather than this one case, so it is left
    /// to that work instead of being partially anticipated here.</para>
    /// </summary>
    public bool IsEndCustomerSale(VehicleEntryModel entry)
    {
        if (entry?.CompanyID is not { } companyID)
            return true;

        var isSupplyChainCompany =
            companyID == DistributorCompanyID
            || (IntermediaryCompanyIDs?.Contains(companyID) ?? false);

        if (!isSupplyChainCompany)
            return true;

        return entry.AccountNumber is { } accountNumber
            && DirectEndCustomerSaleAccountNumbersByCompany is not null
            && DirectEndCustomerSaleAccountNumbersByCompany.TryGetValue(companyID, out var directSaleAccounts)
            && directSaleAccounts?.Contains(accountNumber) == true;
    }
    /// <summary>The HMAC secret key used for signing service item claim requests and the warranty activation token. With no key, no activation token is issued.</summary>
    public string SigningSecretKey { get; set; } = string.Empty;
    /// <summary>How long a generated claim signature or warranty activation token remains valid.</summary>
    public TimeSpan SignatureValidityDuration { get; set; }
    /// <summary>Clock used for all time-dependent lookup output — service-item status/claimability, warranty-active flags and <c>SignatureExpiry</c>. Defaults to <see cref="TimeProvider.System"/>; override with a fixed provider to produce deterministic output for sample/doc generation or tests.</summary>
    public TimeProvider TimeProvider { get; set; } = TimeProvider.System;

    /// <summary>Current UTC time read from <see cref="TimeProvider"/>. Time-dependent evaluators must derive "now" from here (never <see cref="DateTime.UtcNow"/>/<see cref="DateTime.Now"/>) so a fixed provider can freeze their output. UTC is used deliberately so generated output never depends on the generating machine's time zone.</summary>
    internal DateTime GetUtcNow() => (TimeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime;

    /// <summary>Resolver delegate that generates a pre-claim voucher printing URL for vehicle inspection-based claims.</summary>
    public Func<LookupOptionResolverModel<(string VehicleInspectionID, string ServiceItemID)>, ValueTask<string?>>? VehicleInspectionPreClaimVoucherPrintingURLResolver { get; set; }
    /// <summary>Resolver delegate that generates a pre-claim voucher printing URL for service activation-based claims.</summary>
    public Func<LookupOptionResolverModel<(string ServiceActivationID, string ServiceItemID)>, ValueTask<string?>>? ServiceActivationPreClaimVoucherPrintingURLResolver { get; set; }

    /// <summary>Standard warning messages displayed to users before claiming any service item.</summary>
    public List<VehicleItemWarning> StandardItemClaimWarnings { get; set; }

    /// <summary>Resolver delegate that builds the warning shown when claiming a free sequential item would cancel lower-mileage pending items (e.g. claiming the 50K service while the 45K is still pending). Receives the item being claimed and the pending items that claiming it would cancel (the pre-claim mirror of dynamic cancellation). Return null to suppress the warning. When not configured, no skipped-items warning is attached.</summary>
    public Func<LookupOptionResolverModel<(VehicleServiceItemDTO ItemBeingClaimed, List<VehicleServiceItemDTO> SkippedItems)>, ValueTask<VehicleItemWarning?>>? SkippedItemsClaimWarningResolver { get; set; }

    /// <summary>Resolver delegate that builds the warning shown when claiming items on a vehicle that is held by a broker (TBP) that has not invoiced it yet. Receives the broker sale information. Return null to suppress the warning. When not configured, no broker warning is attached.</summary>
    public Func<LookupOptionResolverModel<VehicleBrokerSaleInformation>, ValueTask<VehicleItemWarning?>>? UnInvoicedBrokerClaimWarningResolver { get; set; }

    /// <summary>The minimum stock quantity threshold for distributor stock lookup. Quantities below this are reported as QuantityNotWithinLookupThreshold.</summary>
    public int? DistributorStockPartLookupQuantityThreshold { get; set; }
    /// <summary>Whether to show the actual stock quantity in part lookup results (vs. just availability status). Defaults to false.</summary>
    public bool ShowPartLookupStockQauntity { get; set; } = false;
    /// <summary>Whether the manufacturer part lookup feature is enabled.</summary>
    public bool EnableManufacturerLookup { get; set; }

    /// <summary>
    /// How a vehicle's manufacturer record takes part in the vehicle lookup: which fields take their value
    /// from it. The defaults take nothing, so a host without such records sees no change.
    /// </summary>
    public ManufacturerRecordOptions ManufacturerRecord { get; set; } = new();
    /// <summary>Whether catalog part data should only come from stock records (vs. the dedicated catalog).</summary>
    public bool CatalogPartShouldComeFromStock { get; set; }
    /// <summary>Whether to look up broker stock data for vehicles.</summary>
    public bool LookupBrokerStock { get; set; }
    /// <summary>The storage backend to use for vehicle lookups (CosmosDB or DuckDB).</summary>
    public StorageSources VehicleLookupStorageSource { get; set; }
    /// <summary>
    /// Normalizes a caller-supplied phone number into the tenant's canonical STORED digit form for
    /// golden-customer lookups — golden docs carry phones exactly as the tenant's ingestion
    /// normalized them, and this must match that rule (e.g. one deployment strips its national
    /// country code, another keeps full international digits because several countries share the
    /// tenant). When unset, a neutral default applies: digits only, leading international "00"
    /// stripped. Must be pure and deterministic.
    /// </summary>
    public Func<string, string>? GoldenCustomerPhoneNormalizer { get; set; }
    /// <summary>
    /// Optional suffix appended to the platform-standard Cosmos database names for ALL lookup
    /// reads (e.g. "-alt" resolves "Customers" as "Customers-alt"). Intended for shared-emulator
    /// dev scenarios where more than one projection set coexists on one local emulator; a
    /// production deployment has its own Cosmos account and keeps the standard names (leave unset).
    /// </summary>
    public string? CosmosDatabaseNameSuffix { get; set; }

    /// <summary>
    /// Configures the service-menu lookup, which <c>AddLookupService</c> registers because service menus are
    /// part of the vehicle lookup result. Without this a host has to know to make a second
    /// <c>AddServiceMenuLookup</c> call, and the menu silently runs on defaults — country 0 and no
    /// <see cref="ServiceMenuLookupOptions.CountrySettingsResolver"/>, which is the wrong money for a
    /// single-country deployment.
    /// <code>
    /// services.AddLookupService(options =>
    /// {
    ///     options.ConfigureServiceMenu = menu => menu.DefaultCountryID = 2;
    /// });
    /// </code>
    /// <para>An <see cref="Action{T}"/> rather than a <see cref="ServiceMenuLookupOptions"/> instance, and
    /// that is the whole point: the menu options are registered through the options pattern, so this is
    /// simply one more <c>Configure</c> step on the same builder. Holding an instance here instead would
    /// give the menu settings two homes to merge and would break
    /// <c>AddOptions&lt;ServiceMenuLookupOptions&gt;().Configure&lt;TDependency&gt;(…)</c> — the supported
    /// way to build a resolver out of the host's own services, since this object is constructed before DI
    /// exists.</para>
    /// <para>A host may still call <c>AddServiceMenuLookup</c> directly — it is the only option for menus
    /// WITHOUT the vehicle lookup, and it composes with this: both are <c>Configure</c> actions and run in
    /// registration order, last writer winning.</para>
    /// </summary>
    public Action<ServiceMenuLookupOptions>? ConfigureServiceMenu { get; set; }

    /// <summary>
    /// How this deployment's service history names a scheduled service, read by milestone-based
    /// eligibility conditions.
    /// <para>
    /// <b>Ships empty, and reads nothing until a deployment declares its conventions.</b> The
    /// structure of a service code belongs to the source system: ADP shipping a default would be
    /// one network's writing habits presented as everyone's, and it fails by matching a
    /// plausible-looking fraction rather than by failing — every code it does not fit reads as work
    /// that never happened, which withholds rewards customers have earned and reports nothing.
    /// Declare conventions here, and check them against real data with
    /// <see cref="ServiceCodeCoverageAudit"/>. A host with a source that states the interval
    /// outright replaces the reader entirely through <see cref="ServiceMilestoneOptions.Resolver"/>.
    /// </para>
    /// </summary>
    public ServiceMilestoneOptions ServiceMilestones { get; set; } = new();
}

/// <summary>
/// Input model for the part location name resolver, containing the part number, item type, and location ID to resolve.
/// </summary>
public class PartLocationNameResolverModel
{
    /// <summary>The part number being looked up.</summary>
    public string PartNumber { get; internal set; }
    /// <summary>The item type (e.g., StockPart, CompanyDeadStockPart).</summary>
    public string ItemType { get; internal set; }
    /// <summary>The location/warehouse identifier to resolve into a name.</summary>
    public string LocationID { get; internal set; }

    public PartLocationNameResolverModel(string partNumber, string itemType, string locationID)
    {
        this.PartNumber = partNumber;
        this.ItemType = itemType;
        this.LocationID = locationID;
    }
}

/// <summary>
/// Input to <see cref="LookupOptions.SSCPartStockScopeResolver"/>: the vehicle and the distinct SSC part
/// numbers whose availability is being resolved (so the host can scope by them if it wants). The resolver
/// returns the stock <see cref="ShiftSoftware.ADP.Models.Part.StockPartModel.Location"/> key(s) the current
/// requester may see.
/// </summary>
public class SSCPartAvailabilityScopeRequest
{
    /// <summary>The VIN being looked up.</summary>
    public string VIN { get; }
    /// <summary>The distinct SSC part numbers (as they appear on the recall) whose availability is resolved.</summary>
    public IReadOnlyCollection<string> PartNumbers { get; }

    public SSCPartAvailabilityScopeRequest(string vin, IReadOnlyCollection<string> partNumbers)
    {
        this.VIN = vin;
        this.PartNumbers = partNumbers ?? System.Array.Empty<string>();
    }
}

/// <summary>
/// Input model for the part price resolver, containing the current prices and the lookup source for context-dependent pricing.
/// </summary>
public class PartLookupPriceResoulverModel
{
    /// <summary>The distributor purchase price from the catalog.</summary>
    public decimal? DistributorPurchasePrice { get; set; }
    /// <summary>The per-country/region prices calculated by the evaluator.</summary>
    public IEnumerable<PartPriceDTO> Prices { get; set; }
    /// <summary>The authentication source of the lookup request (used for context-dependent pricing).</summary>
    public PartLookupSource? Source { get; set; }

    public PartLookupPriceResoulverModel()
    {

    }

    public PartLookupPriceResoulverModel(decimal? distributorPurchasePrice, IEnumerable<PartPriceDTO> prices, PartLookupSource? source)
    {
        this.DistributorPurchasePrice = distributorPurchasePrice;
        this.Prices = prices;
        this.Source = source;
    }
}

/// <summary>
/// Generic context model passed to all resolver delegates, providing the DI service provider, the value to resolve, and the current language.
/// </summary>
public class LookupOptionResolverModel<T>
{
    /// <summary>The DI service provider for accessing registered services within the resolver.</summary>
    public IServiceProvider Services { get; internal set; }
    /// <summary>The value to be resolved (type depends on the specific resolver).</summary>
    public T? Value { get; set; }
    /// <summary>The current language code for localized resolution.</summary>
    public string? Language { get; set; }

    public LookupOptionResolverModel(T value,string? language, IServiceProvider services)
    {
        this.Services = services;
        this.Value = value;
        this.Language = language;
    }

    public LookupOptionResolverModel()
    {

    }
}

/// <summary>
/// The department type for categorizing lookups.
/// </summary>
[Docable]
public enum DepartmentType
{
    /// <summary>Sales department.</summary>
    Sales,
    /// <summary>Service/workshop department.</summary>
    Service,
}

/// <summary>
/// The authentication source/method used for part lookup requests.
/// </summary>
[Docable]
public enum PartLookupSource
{
    /// <summary>Authenticated via Google ReCaptcha.</summary>
    ReCaptcha,
    /// <summary>Authenticated via Azure Function key.</summary>
    AzureFunctionKey,
    /// <summary>Authenticated via Firebase App Check.</summary>
    AppCheck,
    /// <summary>Anonymous (unauthenticated) access.</summary>
    Anonymous,
    /// <summary>Authenticated via bearer token.</summary>
    Token,
    /// <summary>Internal system-to-system call.</summary>
    Internal,
}
