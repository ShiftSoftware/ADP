using ShiftSoftware.ADP.Models;

namespace ShiftSoftware.ADP.Lookup.Services.DTOsAndModels.VehicleLookup;

/// <summary>One item of the manufacturer's record.</summary>
[TypeScriptModel]
[Docable]
public class VehicleManufacturerRecordOptionDTO
{
    /// <summary>The manufacturer's own name for the item.</summary>
    public string Name { get; set; }

    /// <summary>The manufacturer's text for it. Empty for a flag.</summary>
    public string Value { get; set; }
}
