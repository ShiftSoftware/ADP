using ShiftSoftware.ADP.Models;
using System;
using System.Collections.Generic;

namespace ShiftSoftware.ADP.Lookup.Services.DTOsAndModels.VehicleLookup;

/// <summary>
/// What the manufacturer says about a vehicle, kept apart from the distributor's own record. It is there for
/// authorized and unauthorized VINs alike, and it never makes a VIN authorized.
/// </summary>
[TypeScriptModel]
[Docable]
public class VehicleManufacturerRecordDTO
{
    /// <summary>The host's name for where the record comes from.</summary>
    public string Source { get; set; }

    /// <summary>When the source was read.</summary>
    public DateTime? RecordedAt { get; set; }

    /// <summary>The full Katashiki as the manufacturer writes it.</summary>
    public string Katashiki { get; set; }

    /// <summary>The manufacturer's catalogue the vehicle belongs to.</summary>
    public string CatalogCode { get; set; }

    /// <summary>The manufacturer's own model name. It may be a catalogue family and not a sales name.</summary>
    public string ModelDescription { get; set; }

    /// <summary>The date the manufacturer gives for the vehicle's production.</summary>
    public DateTime? ProductionDate { get; set; }

    /// <summary>The manufacturer's engine code.</summary>
    public string EngineCode { get; set; }

    /// <summary>The manufacturer's transmission code.</summary>
    public string TransmissionCode { get; set; }

    /// <summary>The exterior colour: the manufacturer's code and the host's description of it.</summary>
    public VehicleManufacturerRecordColorDTO ExteriorColor { get; set; }

    /// <summary>The interior colour: the manufacturer's code and the host's description of it.</summary>
    public VehicleManufacturerRecordColorDTO InteriorColor { get; set; }

    /// <summary>The manufacturer's interior trim code, when it says more than the interior colour.</summary>
    public string InteriorTrimCode { get; set; }

    /// <summary>The manufacturer's own items, in the record's order. An item with an empty value is a flag.</summary>
    public List<VehicleManufacturerRecordOptionDTO> Options { get; set; } = new();

    /// <summary>
    /// The fields of <see cref="VehicleLookupDTO.Identifiers"/> and <see cref="VehicleLookupDTO.VehicleSpecification"/>
    /// whose value was taken from this record: <c>exteriorColor</c>, <c>interiorColor</c>, <c>productionDate</c>,
    /// <c>engineCode</c>, <c>transmissionCode</c>. Empty when the host's options take nothing from it.
    /// </summary>
    public List<string> UsedFor { get; set; } = new();
}
