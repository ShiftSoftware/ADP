using ShiftSoftware.ADP.WarrantyClaims.Shared.Enums;

namespace ShiftSoftware.ADP.WarrantyClaims.Shared.DTOs.WarrantyClaim;

/// <summary>
/// A repair as another system recorded it, to be drafted into a warranty claim for the dealer to complete.
/// The caller decides that the repair qualifies and what kind of claim it is; the module adds only what its
/// lookups know. Whatever the caller leaves empty is left for the dealer.
/// </summary>
public class WarrantyClaimDraftRequest
{
    /// <summary>A key of <c>WarrantyTypes</c>. Required: which kind of claim a repair becomes is the caller's rule.</summary>
    public string WarrantyType { get; set; } = default!;

    public OperationTypes OperationType { get; set; }

    /// <summary>Exported to the manufacturer, so Latin text only. Empty when the other system has none.</summary>
    public string? Condition { get; set; }

    /// <inheritdoc cref="Condition"/>
    public string? Cause { get; set; }

    /// <inheritdoc cref="Condition"/>
    public string? Remedy { get; set; }

    /// <summary>The dealer company the claim belongs to.</summary>
    public long CompanyID { get; set; }

    /// <summary>The dealer branch the claim belongs to. It decides the dealer code and the claim's currency.</summary>
    public long CompanyBranchID { get; set; }

    /// <summary>
    /// One claim per key, for good: the same key again returns the claim it made, deleted or not. Derive it
    /// from what identifies the repair in the other system.
    /// </summary>
    public Guid IdempotencyKey { get; set; }

    /// <summary>The full 17-character VIN.</summary>
    public string VIN { get; set; } = default!;

    public string RepairOrderNo { get; set; } = default!;

    /// <summary>When the vehicle came in.</summary>
    public DateTime? RepairDate { get; set; }

    public DateTime? RepairCompletionDate { get; set; }

    public int? Odometer { get; set; }

    /// <summary>Flat-rate hours are per model year, so without it the labor hours stay empty.</summary>
    public int? YearModel { get; set; }

    /// <summary>A key of <c>Franchises</c>, or null when the brand is not known: the dealer then picks it on the form.</summary>
    public string? Franchise { get; set; }

    /// <summary>
    /// The brand as the host's <see cref="IFlatRateProvider"/> takes it. Without it no flat-rate manual is
    /// read: every labor code becomes a line without hours.
    /// </summary>
    public string? BrandHashID { get; set; }

    /// <summary>A line for the claim's history, saying where the draft came from.</summary>
    public string? HistoryNote { get; set; }

    public List<WarrantyClaimDraftLabor> Labor { get; set; } = new();

    public List<WarrantyClaimDraftPart> Parts { get; set; } = new();
}

public class WarrantyClaimDraftLabor
{
    /// <summary>It becomes a claim labor line only when the flat-rate manual knows it.</summary>
    public string LaborCode { get; set; } = default!;

    public string? PayCode { get; set; }

    /// <summary>
    /// The claim's main operation, when the caller knows it. With none marked, or several, it is the line with
    /// the most flat-rate hours.
    /// </summary>
    public bool MainOperation { get; set; }
}

public class WarrantyClaimDraftPart
{
    public string PartNumber { get; set; } = default!;

    public string? PayCode { get; set; }

    public string? LocalFlag { get; set; }

    /// <summary>Claim quantities are whole numbers; a fraction is rounded up.</summary>
    public decimal Quantity { get; set; }

    /// <summary>Used when the part lookup does not know the part.</summary>
    public string? Description { get; set; }
}

/// <summary>What <c>WarrantyClaimDraftIntake.CreateAsync</c> did with a <see cref="WarrantyClaimDraftRequest"/>.</summary>
public class WarrantyClaimDraftResult
{
    /// <summary>The claim's ID: the new draft's, or the one the key had already made.</summary>
    public long ClaimID { get; set; }

    public string ClaimNumber { get; set; } = default!;

    /// <summary>False when the key had already made a claim. Nothing was written then.</summary>
    public bool Created { get; set; }

    /// <summary>Labor codes of the request that the flat-rate manual does not know and the draft does not claim.</summary>
    public List<string> LaborCodesNotInFlatRate { get; set; } = new();
}
