using ShiftSoftware.ADP.Lookup.Services.Aggregate;
using ShiftSoftware.ADP.Lookup.Services.DTOsAndModels.VehicleLookup;
using ShiftSoftware.ADP.Lookup.Services.Services;
using ShiftSoftware.ADP.Models.Vehicle;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace ShiftSoftware.ADP.Lookup.Services.Evaluators;

/// <summary>
/// Puts the manufacturer's record of a VIN beside the distributor's. It fills the fields the host's
/// <see cref="ManufacturerRecordOptions"/> name, only for a vehicle the distributor has a record of, and returns
/// the record as a response field of its own when the request asks for it.
/// </summary>
public class VehicleManufacturerRecordEvaluator
{
    public const string ExteriorColorField = "exteriorColor";
    public const string InteriorColorField = "interiorColor";
    public const string ProductionDateField = "productionDate";
    public const string EngineCodeField = "engineCode";
    public const string TransmissionCodeField = "transmissionCode";

    private readonly CompanyDataAggregateModel companyDataAggregate;
    private readonly ManufacturerRecordOptions options;
    private readonly IVehicleLookupStorageService storage;

    /// <param name="forThisRequest">
    /// The request's own choice of which source wins (<see cref="VehicleLookupRequestOptions.ManufacturerRecord"/>).
    /// Null takes the host's.
    /// </param>
    public VehicleManufacturerRecordEvaluator(
        CompanyDataAggregateModel companyDataAggregate, LookupOptions lookupOptions, IVehicleLookupStorageService storage,
        ManufacturerRecordOptions forThisRequest = null)
    {
        this.companyDataAggregate = companyDataAggregate;
        this.options = forThisRequest ?? lookupOptions?.ManufacturerRecord ?? new ManufacturerRecordOptions();
        this.storage = storage;
    }

    /// <param name="vehicle">The distributor's record of the vehicle. Null for a VIN it has no record of: nothing is filled then.</param>
    public async Task<VehicleManufacturerRecordDTO> Evaluate(
        VehicleEntryModel vehicle,
        VehicleIdentifiersDTO identifiers,
        VehicleSpecificationDTO specification,
        bool include)
    {
        var record = companyDataAggregate?.ManufacturerRecords?
            .Where(x => x is not null && !x.IsDeleted)
            .OrderByDescending(x => x.RecordedAt ?? DateTime.MinValue)
            .FirstOrDefault();

        if (record is null)
            return null;

        var usedFor = new List<string>();
        var brand = vehicle?.BrandID ?? record.BrandID;
        string exteriorDescription = null, interiorDescription = null;

        if (vehicle is not null && identifiers is not null && specification is not null)
        {
            if (Takes(options.ExteriorColor, identifiers.Color, record.ExteriorColorCode, IsUnknownColor))
            {
                exteriorDescription = await DescribeExterior(record.ExteriorColorCode, brand);
                identifiers.Color = Clean(record.ExteriorColorCode);
                specification.ExteriorColor = exteriorDescription;
                usedFor.Add(ExteriorColorField);
            }

            if (Takes(options.InteriorColor, identifiers.Trim, record.InteriorColorCode, IsUnknownColor))
            {
                interiorDescription = await DescribeInterior(record.InteriorColorCode, brand);
                identifiers.Trim = Clean(record.InteriorColorCode);
                specification.InteriorColor = interiorDescription;
                usedFor.Add(InteriorColorField);
            }

            if (record.ProductionDate is not null && options.ProductionDate != ManufacturerRecordFieldSource.Distributor
                && (options.ProductionDate == ManufacturerRecordFieldSource.Manufacturer || specification.ProductionDate is null)
                && specification.ProductionDate != record.ProductionDate)
            {
                specification.ProductionDate = record.ProductionDate;
                usedFor.Add(ProductionDateField);
            }

            if (options.PowertrainCodes != ManufacturerRecordFieldSource.Distributor)
            {
                if (Clean(record.EngineCode) is { } engineCode)
                {
                    specification.EngineCode = engineCode;
                    usedFor.Add(EngineCodeField);
                }

                if (Clean(record.TransmissionCode) is { } transmissionCode)
                {
                    specification.TransmissionCode = transmissionCode;
                    usedFor.Add(TransmissionCodeField);
                }
            }
        }

        if (!include)
            return null;

        return new VehicleManufacturerRecordDTO
        {
            Source = Clean(record.Source),
            RecordedAt = record.RecordedAt,
            Katashiki = Clean(record.Katashiki),
            CatalogCode = Clean(record.CatalogCode),
            ModelDescription = Clean(record.ModelDescription),
            ProductionDate = record.ProductionDate,
            EngineCode = Clean(record.EngineCode),
            TransmissionCode = Clean(record.TransmissionCode),
            ExteriorColor = await Color(record.ExteriorColorCode, exteriorDescription, code => DescribeExterior(code, brand)),
            InteriorColor = await Color(record.InteriorColorCode, interiorDescription, code => DescribeInterior(code, brand)),
            InteriorTrimCode = Clean(record.InteriorTrimCode),
            Options = (record.Options ?? new Dictionary<string, string>())
                .Where(x => !string.IsNullOrWhiteSpace(x.Key))
                .Select(x => new VehicleManufacturerRecordOptionDTO { Name = x.Key.Trim(), Value = x.Value?.Trim() ?? string.Empty })
                .ToList(),
            UsedFor = usedFor,
        };
    }

    private bool IsUnknownColor(string code) =>
        options.PlaceholderColorCodes?.Any(x => string.Equals(x?.Trim(), code, StringComparison.OrdinalIgnoreCase)) == true;

    /// <summary>Whether the manufacturer's value replaces the distributor's, under the field's option.</summary>
    private static bool Takes(ManufacturerRecordFieldSource source, string distributorValue, string manufacturerValue, Func<string, bool> isPlaceholder)
    {
        var theirs = Clean(manufacturerValue);
        var ours = Clean(distributorValue);

        if (theirs is null || source == ManufacturerRecordFieldSource.Distributor)
            return false;

        if (string.Equals(ours, theirs, StringComparison.OrdinalIgnoreCase))
            return false;

        return source == ManufacturerRecordFieldSource.Manufacturer || ours is null || isPlaceholder(ours);
    }

    private static async Task<VehicleManufacturerRecordColorDTO> Color(string code, string knownDescription, Func<string, Task<string>> describe)
    {
        code = Clean(code);

        if (code is null)
            return null;

        return new VehicleManufacturerRecordColorDTO { Code = code, Description = knownDescription ?? await describe(code) };
    }

    private async Task<string> DescribeExterior(string code, long? brand) =>
        Clean(code) is null || storage is null ? null : Clean((await storage.GetExteriorColorsAsync(code.Trim(), brand))?.Description);

    private async Task<string> DescribeInterior(string code, long? brand) =>
        Clean(code) is null || storage is null ? null : Clean((await storage.GetInteriorColorsAsync(code.Trim(), brand))?.Description);

    private static string Clean(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
