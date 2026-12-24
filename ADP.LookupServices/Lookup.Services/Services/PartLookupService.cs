using ShiftSoftware.ADP.Lookup.Services.DTOsAndModels.Part;
using ShiftSoftware.ADP.Lookup.Services.DTOsAndModels.Shared;
using ShiftSoftware.ADP.Lookup.Services.Evaluators;
using ShiftSoftware.ADP.Models.Enums;
using ShiftSoftware.ADP.Models.Part;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace ShiftSoftware.ADP.Lookup.Services.Services;

public class PartLookupService
{
    private readonly PartLookupCosmosService partLookupCosmosService;
    private readonly IPartLookupStorageService storage;
    private readonly IServiceProvider services;
    private readonly ILogCosmosService logCosmosService;
    private readonly LookupOptions options;

    /// <summary>
    /// The part records come from <paramref name="storage"/> (Cosmos by default, or DuckDB over a
    /// read snapshot or a Hawta store or published set). The manufacturer-lookup requests and the
    /// lookup log stay in Cosmos whatever the storage.
    /// </summary>
    public PartLookupService(
        PartLookupCosmosService partLookupCosmosService,
        IPartLookupStorageService storage,
        IServiceProvider services,
        ILogCosmosService logCosmosService,
        LookupOptions options)
    {
        this.partLookupCosmosService = partLookupCosmosService;
        this.storage = storage ?? new CosmosPartLookupStorageService(partLookupCosmosService);
        this.services = services;
        this.logCosmosService = logCosmosService;
        this.options = options;
    }

    /// <summary>The part records come from Cosmos.</summary>
    public PartLookupService(
        PartLookupCosmosService partLookupCosmosService,
        IServiceProvider services,
        ILogCosmosService logCosmosService,
        LookupOptions options)
        : this(partLookupCosmosService, null, services, logCosmosService, options)
    {
    }

    /// <summary>
    /// Looks up one part. The number is searched without its hyphens first, because people type hyphens in
    /// numbers that are stored without them. If nothing is found, it is searched exactly as passed, because some
    /// parts are stored with their hyphens. The result carries the number that was found.
    /// </summary>
    /// <remarks>
    /// The number as passed counts only when it has a catalog record. A store can hold stock or order rows with
    /// hyphens for parts whose catalog is stored without them, and those rows alone have no name and no price.
    /// </remarks>
    public async Task<PartLookupDTO> LookupAsync(
        string partNumber,
        int? distributorStockLookupQuantity = null,
        PartLookupLogInfo? logInfo = null,
        string language = "en",
        PartLookupSource? source = null,
        bool skipLogging = false)
    {
        var passed = partNumber;
        partNumber = WithoutHyphens(passed);

        var data = await storage.GetAggregatePartAsync(partNumber);

        if (data == null && partNumber != passed)
        {
            partNumber = passed;
            data = await storage.GetAggregatePartAsync(partNumber);

            if (!HasCatalog(data))
                return null;
        }

        if (data == null)
            return null;

        var result = await BuildAsync(partNumber, data, distributorStockLookupQuantity, language, source);

        if (!skipLogging)
        {
            var logId = await logCosmosService.LogPartLookupAsync(logInfo, result, distributorStockLookupQuantity);

            result.LogId = logId;
        }

        return result;
    }

    /// <summary>
    /// Looks up many parts with one storage read, then evaluates each part as <see cref="LookupAsync"/>
    /// does (the host's resolvers run per part, as they do there). Nothing is logged. The result is
    /// keyed by the part numbers exactly as passed; a part the storage does not know is not in it.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, PartLookupDTO>> LookupManyAsync(
        IEnumerable<string> partNumbers,
        int? distributorStockLookupQuantity = null,
        string language = "en",
        PartLookupSource? source = null)
    {
        var requested = (partNumbers ?? [])
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        // Both forms of every number in the one read; the number without hyphens wins, as in LookupAsync.
        var data = await storage.GetAggregatePartsAsync(
            requested.Concat(requested.Select(WithoutHyphens)).Distinct(StringComparer.Ordinal));

        var result = new Dictionary<string, PartLookupDTO>(StringComparer.Ordinal);
        foreach (var passed in requested)
        {
            var stripped = WithoutHyphens(passed);

            if (data.TryGetValue(stripped, out var aggregate) && aggregate is not null)
                result[passed] = await BuildAsync(stripped, aggregate, distributorStockLookupQuantity, language, source);
            else if (data.TryGetValue(passed, out aggregate) && HasCatalog(aggregate))
                result[passed] = await BuildAsync(passed, aggregate, distributorStockLookupQuantity, language, source);
        }

        return result;
    }

    private static string WithoutHyphens(string partNumber) => partNumber?.Replace("-", "");

    private static bool HasCatalog(PartAggregateCosmosModel data) => data?.CatalogParts?.Any(x => x is not null) == true;

    private async Task<PartLookupDTO> BuildAsync(
        string partNumber,
        PartAggregateCosmosModel data,
        int? distributorStockLookupQuantity,
        string language,
        PartLookupSource? source)
    {
        var cosmosPartCatalog = data.CatalogParts.FirstOrDefault();

        var priceEvaluation = await new PartPriceEvaluator(data, options, services).Evaluate(source, language);

        var result = new PartLookupDTO
        {
            PartNumber = partNumber,
            PartDescription = cosmosPartCatalog?.PartName,
            LocalDescription = cosmosPartCatalog?.LocalDescription,
            ProductGroup = cosmosPartCatalog?.ProductGroup,
            BinType = cosmosPartCatalog?.BinType,
            CubicMeasure = cosmosPartCatalog?.CubicMeasure,
            Length = cosmosPartCatalog?.Length is not null && cosmosPartCatalog?.Length > 0 ? cosmosPartCatalog?.Length : cosmosPartCatalog?.Dimension1,
            Width = cosmosPartCatalog?.Width is not null && cosmosPartCatalog?.Width > 0 ? cosmosPartCatalog?.Width : cosmosPartCatalog?.Dimension2,
            Height = cosmosPartCatalog?.Height is not null && cosmosPartCatalog?.Height > 0 ? cosmosPartCatalog?.Height : cosmosPartCatalog?.Dimension3,
            GrossWeight = cosmosPartCatalog?.GrossWeight,
            HSCode = cosmosPartCatalog?.HSCode,
            NetWeight = cosmosPartCatalog?.NetWeight,
            Origin = cosmosPartCatalog?.Origin,
            PNC = cosmosPartCatalog?.PNC,
            HSCodes = null,
            LogId = null,
            SupersededTo = cosmosPartCatalog?.SupersededTo?.Select(x => x.PartNumber),
            SupersededFrom = cosmosPartCatalog?.SupersededFrom?.Select(x => x.PartNumber),
            ShowManufacturerPartLookup = !(options?.EnableManufacturerLookup ?? false) ? false : CalculateShowManufacturerPartLookup(distributorStockLookupQuantity, data.StockParts?.Sum(x => x.AvailableQuantity) ?? 0, options),
            DistributorPurchasePrice = priceEvaluation.distributorPurchasePrice,
            Prices = priceEvaluation.prices,
            DeadStock = await new PartDeadStockEvaluator(data, options, services).Evaluate(language),
            StockParts = await new PartStockEvaluator(data, options, services).Evaluate(distributorStockLookupQuantity, language),
        };

        return result;
    }

    public async Task<string> ManufacturerPartLookupRequestAsync(ManufacturerPartLookupRequestDTO dto, long? userId, string? userEmail, long? companyId = null, long? companyBranchId = null)
    {
        var id = Guid.NewGuid().ToString();

        var model = new ManufacturerPartLookupModel
        {
            PartNumber = dto.PartNumber?.Trim(),
            Quantity = dto.Quantity,
            BranchID = companyBranchId,
            CompanyID = companyId,
            id = id,
            LogId = dto.LogId,
            OrderType = dto.OrderType,
            UserID = userId,
            Status = ManufacturerPartLookupStatus.Pending,
            UserEmail = userEmail,
            CreateDate = DateTimeOffset.UtcNow
        };

        await partLookupCosmosService.InsertManufacturerPartLookupAsync(model);

        return id;
    }

    public async Task<ManufacturerPartLookupModel> UpdateManufacturerPartLookupStatusAsync(string id, string partNumber, ManufacturerPartLookupStatus status, IEnumerable<KeyValuePair<string, string>>? lookupResult = null)
    {
        return await partLookupCosmosService.UpdateManufacturerPartLookupStatusAsync(id, partNumber, status, lookupResult);
    }

    public async Task<IEnumerable<ManufacturerPartLookupResponseDTO>> GetManufacturerPartLookupsByStatusAsync(ManufacturerPartLookupStatus status, int top = 10)
    {
        return (await partLookupCosmosService.GetManufacturerPartLookupsByStatusAsync(status, top))
            .Select(x => new ManufacturerPartLookupResponseDTO
            {
                id = x.id,
                PartNumber = x.PartNumber,
                OrderType = x.OrderType,
                Status = x.Status,
                Quantity = x.Quantity,
                ManufacturerResult = x.ManufacturerResult.Select(y => new KeyValuePairDTO
                {
                    Key = y.Key,
                    Value = y.Value
                })
            });
    }

    public async Task<ManufacturerPartLookupResponseDTO?> GetManufacturerPartLookupByStatusAsync(ManufacturerPartLookupStatus status)
    {
        var model = await partLookupCosmosService.GetManufacturerPartLookupByStatusAsync(status);
        if (model is null) return null;

        return new ManufacturerPartLookupResponseDTO
        {
            id = model.id,
            PartNumber = model.PartNumber,
            OrderType = model.OrderType,
            Status = model.Status,
            Quantity = model.Quantity
        };
    }

    public async Task<ManufacturerPartLookupResponseDTO?> GetManufacturerPartLookupAsync(string id, string partNumber)
    {
        var model = await partLookupCosmosService.GetManufacturerPartLookupAsync(id, partNumber);
        if (model is null) return null;

        return new ManufacturerPartLookupResponseDTO
        {
            id = model.id,
            PartNumber = model.PartNumber,
            OrderType = model.OrderType,
            Status = model.Status,
            Quantity = model.Quantity,
            ManufacturerResult = model.ManufacturerResult.Select(x => new KeyValuePairDTO
            {
                Key = x.Key,
                Value = x.Value
            }),
        };
    }

    internal static bool CalculateShowManufacturerPartLookup(
        int? requestedQuantity,
        decimal availableQuantity,
        LookupOptions options)
    {
        // If it already exceeds threshold, no need to show manufacturer lookup
        if ((requestedQuantity >= options.DistributorStockPartLookupQuantityThreshold.GetValueOrDefault() && !options.ShowPartLookupStockQauntity))
            return false;

        if (requestedQuantity is null)
            return false;

        if (requestedQuantity > availableQuantity)
            return true;

        return false;
    }
}
