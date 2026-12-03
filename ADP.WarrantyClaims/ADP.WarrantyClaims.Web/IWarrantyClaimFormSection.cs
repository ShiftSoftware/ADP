using ShiftSoftware.ADP.WarrantyClaims.Shared.DTOs.WarrantyClaim;

namespace ShiftSoftware.ADP.WarrantyClaims.Web;

/// <summary>
/// Consumer plug-in for a section at the top of the claim form: something a host knows about a claim that the
/// module does not, such as where a drafted claim came from and whether its source has changed since.
/// A consumer registers one or more implementations in DI; the form renders each that applies to the claim.
/// </summary>
public interface IWarrantyClaimFormSection
{
    /// <summary>True if this section has something to show for the claim.</summary>
    bool AppliesTo(WarrantyClaimDTO claim);

    /// <summary>
    /// A Blazor component that renders the section. It must expose a
    /// <c>[Parameter] public WarrantyClaimDTO Claim { get; set; }</c> (the form model).
    /// </summary>
    Type ComponentType { get; }
}
