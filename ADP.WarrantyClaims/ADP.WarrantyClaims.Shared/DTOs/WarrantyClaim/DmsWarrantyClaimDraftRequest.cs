using ShiftSoftware.ADP.WarrantyClaims.Shared.Constants;

namespace ShiftSoftware.ADP.WarrantyClaims.Shared.DTOs.WarrantyClaim;

/// <summary>
/// A closed warranty work order from a dealer's DMS, as the caller read it, to be drafted into a warranty
/// claim by <c>WarrantyClaimRepository.CreateDmsDraftAsync</c>. The caller decides that the work order
/// qualifies (warranty repair type, not SSC, after the dealer's cutoff); this only describes it.
/// </summary>
public class DmsWarrantyClaimDraftRequest
{
    /// <summary>The dealer company the claim belongs to.</summary>
    public long CompanyID { get; set; }

    /// <summary>The dealer branch the claim belongs to. Required: it decides the dealer code and the claim's currency.</summary>
    public long CompanyBranchID { get; set; }

    /// <summary>Identifies the work order; one claim per value. At most 200 characters.</summary>
    public string SourceRef { get; set; } = default!;

    /// <summary>A hash of the work order's lines, stored to tell later whether the work order changed.</summary>
    public string? SourceHash { get; set; }

    /// <summary>The full 17-character VIN.</summary>
    public string VIN { get; set; } = default!;

    /// <summary>The work order number, used as the claim's repair order number.</summary>
    public string RepairOrderNo { get; set; } = default!;

    /// <summary>When the vehicle came in (the work order's open date).</summary>
    public DateTime? RepairDate { get; set; }

    /// <summary>When the work order was closed.</summary>
    public DateTime? RepairCompletionDate { get; set; }

    public int? Odometer { get; set; }

    /// <summary>The vehicle's model year. Flat-rate hours are per model year, so without it the labor hours stay empty.</summary>
    public int? YearModel { get; set; }

    /// <summary>
    /// <see cref="Franchises.Toyota"/> or <see cref="Franchises.Lexus"/> key, or null when the vehicle's brand is not
    /// known: the draft is still made, with the franchise left for the dealer and the labor not checked against the
    /// flat-rate manual (it is per brand).
    /// </summary>
    public string? Franchise { get; set; }

    public List<DmsWarrantyClaimDraftLabor> Labor { get; set; } = new();

    public List<DmsWarrantyClaimDraftPart> Parts { get; set; } = new();
}

public class DmsWarrantyClaimDraftLabor
{
    /// <summary>The DMS labor code. It becomes a claim labor line only when the flat-rate manual knows it.</summary>
    public string LaborCode { get; set; } = default!;

    /// <summary>The DMS description of the work, for the dealer's reference.</summary>
    public string? Description { get; set; }
}

public class DmsWarrantyClaimDraftPart
{
    public string PartNumber { get; set; } = default!;

    /// <summary>The quantity the DMS sold. Claim quantities are whole numbers; a fraction is rounded up.</summary>
    public decimal Quantity { get; set; }

    /// <summary>The DMS description of the part, used when the part lookup does not find it.</summary>
    public string? Description { get; set; }
}
