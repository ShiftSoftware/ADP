using System.ComponentModel;

namespace ShiftSoftware.ADP.WarrantyClaims.Shared.Enums;

/// <summary>
/// What happened in the dealer's DMS to the work order a <see cref="ClaimSource.Dms"/> claim was drafted
/// from, after the draft was created. The claim itself is never changed by it: the dealer is told and decides.
/// </summary>
public enum DmsSourceChange
{
    [Description("None")]
    None = 0,

    /// <summary>The work order is still closed, but its lines changed (labor, parts, quantities, odometer, dates).</summary>
    [Description("Work order changed in DMS")]
    Changed = 1,

    /// <summary>The work order is no longer closed in the DMS: it was reopened or deleted.</summary>
    [Description("Work order reopened or deleted in DMS")]
    Reopened = 2,
}
