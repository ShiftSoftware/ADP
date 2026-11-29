using System;
using System.Collections.Generic;

namespace ShiftSoftware.ADP.Models.Vehicle;

/// <summary>
/// What the manufacturer says about one vehicle, as a host read it from the manufacturer's own source.
/// It is a raw record beside the distributor's own: it never makes a vehicle authorized, and nothing the
/// distributor owns is changed by it. Each host loads its own records, one per VIN and source.
/// </summary>
[Docable]
public class ManufacturerVehicleRecordModel : IPartitionedItem, IBrandProps, ICompanyProps
{
    [DocIgnore]
    public string id { get; set; }

    /// <summary>
    /// The Vehicle Identification Number (VIN) this record describes.
    /// </summary>
    public string VIN { get; set; }

    [DocIgnore]
    public string ItemType => ModelTypes.ManufacturerVehicleRecord;

    [DocIgnore]
    public long? BrandID { get; set; }

    /// <summary>
    /// The Brand Hash ID from the Identity System. It says in which brand the colour codes are looked up.
    /// </summary>
    public string BrandHashID { get; set; }

    /// <summary>
    /// The full Katashiki as the manufacturer writes it.
    /// </summary>
    public string Katashiki { get; set; }

    /// <summary>
    /// The manufacturer's catalogue the vehicle belongs to.
    /// </summary>
    public string CatalogCode { get; set; }

    /// <summary>
    /// The manufacturer's own model name. It may be a catalogue family and not a sales name.
    /// </summary>
    public string ModelDescription { get; set; }

    /// <summary>
    /// The date the manufacturer gives for the vehicle's production. A source that knows only the month gives its first day.
    /// </summary>
    public DateTime? ProductionDate { get; set; }

    /// <summary>
    /// The manufacturer's engine code.
    /// </summary>
    public string EngineCode { get; set; }

    /// <summary>
    /// The manufacturer's transmission code.
    /// </summary>
    public string TransmissionCode { get; set; }

    /// <summary>
    /// The exterior colour code, in the code system of the host's colour tables.
    /// </summary>
    public string ExteriorColorCode { get; set; }

    /// <summary>
    /// The interior colour code, in the code system of the host's colour tables.
    /// </summary>
    public string InteriorColorCode { get; set; }

    /// <summary>
    /// The manufacturer's interior trim code, when it says more than the interior colour.
    /// </summary>
    public string InteriorTrimCode { get; set; }

    /// <summary>
    /// The manufacturer's own item names and their texts. An item with an empty text is a flag and is kept.
    /// </summary>
    public Dictionary<string, string> Options { get; set; } = new Dictionary<string, string>();

    /// <summary>
    /// The host's name for where the record comes from. It is shown and never interpreted.
    /// </summary>
    public string Source { get; set; }

    /// <summary>
    /// When the source was read.
    /// </summary>
    public DateTime? RecordedAt { get; set; }

    [DocIgnore]
    public long? CompanyID { get; set; }

    /// <summary>
    /// The Company Hash ID from the Identity System. Empty when the record belongs to no company.
    /// </summary>
    public string CompanyHashID { get; set; }

    /// <summary>
    /// Indicates whether this record has been deleted.
    /// </summary>
    public bool IsDeleted { get; set; }
}
