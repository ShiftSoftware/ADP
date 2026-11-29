using ShiftSoftware.ADP.Models;
using System.Collections.Generic;

namespace ShiftSoftware.ADP.Lookup.Services;

/// <summary>
/// Which source a field of the lookup takes its value from, for a vehicle that has both a distributor's record
/// and a manufacturer's record.
/// </summary>
[Docable]
public enum ManufacturerRecordFieldSource
{
    /// <summary>The distributor's value, always.</summary>
    Distributor = 0,

    /// <summary>The distributor's value. The manufacturer's when the distributor's is empty or a placeholder.</summary>
    FillFromManufacturer = 1,

    /// <summary>The manufacturer's value when its record has one, else the distributor's.</summary>
    Manufacturer = 2,
}

/// <summary>
/// How a vehicle's manufacturer record takes part in the lookup. With the defaults it changes no value: every
/// field stays the distributor's. A vehicle's identity (VIN, variant, Katashiki, brand) is never an option, and
/// nothing is taken from the record for a VIN the distributor has no record of.
/// </summary>
[Docable]
public class ManufacturerRecordOptions
{
    /// <summary>The exterior colour: the identifiers' colour code and the specification's description.</summary>
    public ManufacturerRecordFieldSource ExteriorColor { get; set; }

    /// <summary>The interior colour: the identifiers' trim code and the specification's description.</summary>
    public ManufacturerRecordFieldSource InteriorColor { get; set; }

    /// <summary>The specification's production date.</summary>
    public ManufacturerRecordFieldSource ProductionDate { get; set; }

    /// <summary>
    /// The specification's engine and transmission codes. A distributor's record has no such codes, so any
    /// value but <see cref="ManufacturerRecordFieldSource.Distributor"/> shows the manufacturer's.
    /// </summary>
    public ManufacturerRecordFieldSource PowertrainCodes { get; set; }

    /// <summary>
    /// The colour codes a distributor's record uses for "not known". <see cref="ManufacturerRecordFieldSource.FillFromManufacturer"/>
    /// treats them as empty. Compared without regard to case.
    /// </summary>
    public List<string> PlaceholderColorCodes { get; set; } = new();
}
