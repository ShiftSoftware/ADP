using System.ComponentModel;

namespace ShiftSoftware.ADP.WarrantyClaims.Shared.Enums;

/// <summary>Where a warranty claim came from.</summary>
public enum ClaimSource
{
    /// <summary>Typed in by a dealer or the distributor on the claim form.</summary>
    [Description("Manual")]
    Manual = 0,

    /// <summary>
    /// Drafted by the system from a closed warranty work order in the dealer's DMS. The work order is
    /// identified by <c>SourceRef</c> on the claim.
    /// </summary>
    [Description("DMS")]
    Dms = 1,
}
