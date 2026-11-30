using Microsoft.EntityFrameworkCore;
using ShiftSoftware.ADP.Cases.Data.Entities;
using ShiftSoftware.ADP.Cases.Shared;
using ShiftSoftware.ADP.Models.Enums;
using ShiftSoftware.ADP.WarrantyClaims.Shared.Enums;
using ShiftSoftware.ShiftEntity.Core;
using ShiftSoftware.ShiftEntity.Core.Flags;
using ShiftSoftware.ShiftEntity.Model.Flags;
using ShiftSoftware.ShiftEntity.Model.Replication;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace ShiftSoftware.ADP.WarrantyClaims.Data.Entities;

[TemporalShiftEntity]
[Index(nameof(ClaimNumber))]
[Index(nameof(VIN))]
[Index(nameof(ProcessDate))]
// One claim per DMS work order. SourceRef is null on every manual claim, and SQL Server's unique index
// filters nulls out (EF adds "WHERE [SourceRef] IS NOT NULL"), so manual claims are unaffected.
// A soft-deleted claim keeps its SourceRef on purpose: a draft the dealer deleted is not drafted again.
[Index(nameof(SourceRef), IsUnique = true)]
public class WarrantyClaim : ShiftEntity<WarrantyClaim>,
    IClaim,
    IHasDocumentCurrency,
    IEntityHasCompany<WarrantyClaim>,
    IEntityHasCompanyBranch<WarrantyClaim>,
    IEntityHasUniqueHash<WarrantyClaim>,
    IShiftEntityReplication
{
    public string ClaimNumber { get; set; } = default!;
    public string? InvoiceNo { get; set; }
    public string? DealerCode { get; set; } = default!;
    public string? DealerClaimNo { get; set; } = default!;
    public DateTime? DateOfReceipt { get; set; }
    public ProcessFlags ProcessFlg { get; set; }
    public string WarrantyType { get; set; } = default!;
    public string Franchise { get; set; } = default!;

    [Column(TypeName = "varchar")]
    [MaxLength(1)]
    public string? AP1 { get; set; }
    [Column(TypeName = "varchar")]
    [MaxLength(1)]
    public string? AP2 { get; set; }
    [Column(TypeName = "varchar")]
    [MaxLength(1)]
    public string? AP3 { get; set; }
    [Column(TypeName = "varchar")]
    [MaxLength(1)]
    public string? AP4 { get; set; }
    [Column(TypeName = "varchar")]
    [MaxLength(1)]
    public string? AP5 { get; set; }
    public bool NV { get; set; }
    public int? FV { get; set; }
    public string VIN_WMI { get; set; } = default!;
    public string VIN_VDS { get; set; } = default!;
    public string VIN_CD { get; set; } = default!;
    public string VIN_VIS { get; set; } = default!;
    public DateTime? DeliveryDate { get; set; }
    public bool PreDelivery { get; set; }
    public DateTime? RepairDate { get; set; }
    public DateTime? RepairCompletionDate { get; set; }
    public int? Odometer { get; set; }
    public KMFlags KMFlg { get; set; }
    public string RepairOrderNo { get; set; } = default!;
    public string DataID { get; set; } = default!;
    public string? LaborOperationNoMain { get; set; }
    public decimal LaborRate { get; set; }
    public decimal LaborRateJPY { get; set; }


    [Precision(18, 1)]
    public decimal? HourTotal { get; set; }
    [Precision(18, 1)]
    public decimal? HourTotalDistributor { get; set; }
    public decimal? LaborTotalAmount { get; set; }
    public decimal? LaborTotalAmountDistributor { get; set; }
    public decimal? SubletTotalAmount { get; set; }
    public decimal? SubletTotalAmountDistributor { get; set; }
    public string? SubletDescription { get; set; }
    public string? T1 { get; set; }
    public string? T2 { get; set; }
    public string? T3_1 { get; set; }
    public string? T3_2 { get; set; }
    public string? T3_3 { get; set; }
    public string? T3_4 { get; set; }
    public string? T3_5 { get; set; }
    public string? T3_6 { get; set; }
    public string? T3_7 { get; set; }
    public string Condition { get; set; } = default!;
    public string Cause { get; set; } = default!;
    public string Remedy { get; set; } = default!;
    public string? OFPLocalFlag { get; set; }
    public string? OFP { get; set; }
    public decimal? PartsTotalAmount { get; set; }
    public decimal? PartsTotalAmountDistributor { get; set; }
    public decimal? TotalClaimAmount { get; set; }
    public decimal? TotalClaimAmountDistributor { get; set; }
    public DateTime? ProcessDate { get; set; }
    public DateTime? DistributorProcessDate { get; set; }
    public int? LaborAdjustment { get; set; }
    public int? SubletAdjustment { get; set; }
    public int? PartsAdjustment { get; set; }
    public string? DistComment1 { get; set; }
    public ClaimStatus? ClaimStatus { get; set; }
    public WarrantyManufacturerClaimStatus? ManufacturerStatus { get; set; }
    public string? DistributorErrorMessage { get; set; }
    public DateTime? AcInstallDate { get; set; }
    public int? AcInstallKm { get; set; }
    public string? ACPreviousRepairOrderNo { get; set; }
    public DateTime? AcPreviousRepairDate { get; set; }
    public int? AcPreviousRepairKm { get; set; }
    public string? AcPreviousInvoiceNo { get; set; }
    public string? AcCurrentInvoiceNo { get; set; }
    public bool? SpecialServiceCampaign { get; set; }
    public string? SSCCampaignCode { get; set; }
    public long? FreeServiceRegisteredVehicleId { get; set; }
    public int? FreeServiceBreakPart { get; set; }
    public string? DealerComments { get; set; }
    public string VIN { get; set; } = default!;
    public string? ModelCode { get; set; }
    public int? YearModel { get; set; }
    public string? Katashiki { get; set; }

    public OperationTypes OperationType { get; set; }

    public string? BatteryTestCode11 { get; set; }
    public string? BatteryTestCode12 { get; set; }
    public string? BatteryTestCode21 { get; set; }
    public string? BatteryTestCode22 { get; set; }
    public string? TSB { get; set; }

    public virtual ICollection<WarrantyClaimLaborLine> WarrantyClaimLaborLines { get; set; } = new HashSet<WarrantyClaimLaborLine>();
    public virtual ICollection<WarrantyClaimSubletLine> WarrantyClaimSubletLines { get; set; } = new HashSet<WarrantyClaimSubletLine>();
    public virtual ICollection<WarrantyClaimPartLine> WarrantyClaimPartLines { get; set; } = new HashSet<WarrantyClaimPartLine>();
    public long? CompanyID { get; set; }
    public long? CompanyBranchID { get; set; }

    //public virtual ICollection<WarrantyClaimCSVEntry> WarrantyClaimCSVEntries { get; set; } = new HashSet<WarrantyClaimCSVEntry>();

    public long? CertificateID { get; set; }
    public virtual Certificate? Certificate { get; set; }

    // The dealer side of the claim (LaborRate, part Price, sublet Amount and the totals without a
    // Distributor or JPY suffix) is in this currency. The distributor side stays in USD and the
    // manufacturer side in JPY. CurrencyRate is units of Currency per 1 USD, and the *USD members hold
    // the USD equivalents computed on save (WarrantyClaimService.UpdateCurrencyAmounts).
    [Column(TypeName = "varchar")]
    [MaxLength(3)]
    public string Currency { get; set; } = DocumentCurrency.USD;

    [Precision(18, 6)]
    public decimal CurrencyRate { get; set; } = 1;

    public decimal LaborRateUSD { get; set; }

    // The distributor's labor rate per hour in USD, from the WarrantyLaborRate row the claim was created at, like a
    // part line's DistributorPrice next to its Price. Null means the dealer's labor rate in USD: every claim saved
    // before this column existed, and every claim of a host without labor rate rows.
    [Precision(18, 2)]
    public decimal? LaborRateDistributor { get; set; }

    public decimal? LaborTotalAmountUSD { get; set; }
    public decimal? SubletTotalAmountUSD { get; set; }
    public decimal? PartsTotalAmountUSD { get; set; }
    public decimal? TotalClaimAmountUSD { get; set; }


    public int? InvoiceCurrency { get; set; }
    public decimal? PRR1 { get; set; }
    public decimal? LaborExchangeRate { get; set; }
    public decimal? PartExchangeRate { get; set; }
    public decimal? SubletExchangeRate { get; set; }


    public decimal? LaborTotalAmountDistributorJPY { get; set; }
    public decimal? SubletTotalAmountJPY { get; set; }
    public decimal? SubletTotalAmountDistributorJPY { get; set; }
    public decimal? PartsTotalAmountDistributorJPY { get; set; }
    public decimal? TotalClaimAmountDistributorJPY { get; set; }

    public decimal? ManufacturerSettledLaborTotalAmountJPY { get; set; }
    public decimal? ManufacturerSettledSubletTotalAmountJPY { get; set; }
    public decimal? ManufacturerSettledPartsTotalAmountJPY { get; set; }
    public decimal? ManufacturerSettledTotalClaimAmountJPY { get; set; }
    public decimal? ManufacturerSettledTotalClaimAmount { get; set; }


    public long? ManufacturerSettlmentSheetID { get; set; }
    public virtual ManufacturerSettlmentSheet? ManufacturerSettlmentSheet { get; set; }


    /// <summary>
    /// Temp: Only to store cleared invoice number that were manually assigned before Manufacturer Settlement import feature
    /// </summary>
    public string? LegacyInvoiceNumber { get; set; }

    public string? ManufacturerErrorMessage { get; set; }

    public long? ReferenceWarrantyClaimID { get; set; }
    public virtual WarrantyClaim? ReferenceWarrantyClaim { get; set; }

    public string? Attachments { get; set; }
    public bool HasAttachment { get; set; }

    // ── Drafted from the dealer's DMS ─────────────────────────────────────────────────────────────
    // Set by the system only (WarrantyClaimRepository.CreateDmsDraftAsync); the claim's write map ignores
    // them, so a save from the claim form can neither set nor clear them.

    public ClaimSource Source { get; set; }

    /// <summary>
    /// The DMS work order the claim was drafted from, as the caller identifies it (e.g. company + VIN +
    /// work order number). Unique: one claim per work order.
    /// </summary>
    [MaxLength(200)]
    public string? SourceRef { get; set; }

    /// <summary>
    /// A hash of the work order's lines as the claim last saw them: when the draft was made, then whenever a change
    /// in the DMS was reported on it (<see cref="DmsChange"/>), so the same change is not reported again. Null when
    /// the work order was last seen reopened or deleted.
    /// </summary>
    [Column(TypeName = "varchar")]
    [MaxLength(128)]
    public string? SourceHash { get; set; }

    /// <summary>What happened to the work order in the DMS after the draft was made, if anything.</summary>
    public DmsSourceChange DmsChange { get; set; }

    public DateTimeOffset? DmsChangedAt { get; set; }

    /// <summary>
    /// The work order's labor and parts as the DMS describes them, for the dealer's reference while
    /// completing the claim. Never exported (it is usually Cyrillic).
    /// </summary>
    public string? DmsLaborText { get; set; }

    public string? LastReplicationStamp { get; set; }
    public DateTimeOffset? LastReplicationDate { get; set; }

    public string? CalculateUniqueHash()
    {
        return this.ClaimNumber;
    }

    public string GetClaimIdentifier()
    {
        return ClaimNumber;
    }
}
