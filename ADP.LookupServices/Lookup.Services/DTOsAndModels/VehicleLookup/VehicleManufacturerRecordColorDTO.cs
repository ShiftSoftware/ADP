using ShiftSoftware.ADP.Models;

namespace ShiftSoftware.ADP.Lookup.Services.DTOsAndModels.VehicleLookup;

/// <summary>A colour of the manufacturer's record.</summary>
[TypeScriptModel]
[Docable]
public class VehicleManufacturerRecordColorDTO
{
    /// <summary>The manufacturer's colour code.</summary>
    public string Code { get; set; }

    /// <summary>The host's description of that code. Null when the host's colour tables do not know it.</summary>
    public string Description { get; set; }
}
