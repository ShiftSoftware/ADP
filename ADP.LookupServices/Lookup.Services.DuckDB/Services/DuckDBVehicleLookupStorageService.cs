using ShiftSoftware.ADP.Lookup.Services.Aggregate;
using ShiftSoftware.ADP.Models;
using ShiftSoftware.ADP.Models.Customer;
using ShiftSoftware.ADP.Models.Part;
using ShiftSoftware.ADP.Models.Service;
using ShiftSoftware.ADP.Models.TBP;
using ShiftSoftware.ADP.Models.Vehicle;
using ShiftSoftware.ShiftEntity.Core;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data.Common;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;

namespace ShiftSoftware.ADP.Lookup.Services.Services;

public class DuckDBVehicleLookupStorageService(global::DuckDB.NET.Data.DuckDBConnection connection, IHashIdService hashIdService)
    : IVehicleLookupStorageService
{
    private const int AggregateVinChunkSize = 500;
    private static readonly TimeSpan ServiceItemCacheTtl = TimeSpan.FromMinutes(5);

    private readonly object serviceItemsCacheLock = new();
    private List<ServiceItemModel>? serviceItemsCache;
    private DateTimeOffset serviceItemsCacheExpiresAt = DateTimeOffset.MinValue;

    private readonly ConcurrentDictionary<(string Variant, long? Brand), VehicleModelModel> vehicleModelCache = new();
    private readonly ConcurrentDictionary<(string ColorCode, long? Brand), ColorModel> exteriorColorCache = new();
    private readonly ConcurrentDictionary<(string TrimCode, long? Brand), ColorModel> interiorColorCache = new();
    private readonly ConcurrentDictionary<(string CustomerId, long? CompanyId), CustomerModel> customerCache = new();
    private readonly ConcurrentDictionary<(long? BrandId, string Vin), List<TBP_StockModel>> brokerStockCache = new();
    private readonly ConcurrentDictionary<(string Wmi, string Vds), VinModelMappingModel> vinModelMappingCache = new();

    #region Aggregated Company Data

    public async Task<CompanyDataAggregateModel> GetAggregatedCompanyData(string vin)
    {
        vin = NormalizeVin(vin);

        var aggregate = new CompanyDataAggregateModel
        {
            VIN = vin,
        };

        if (string.IsNullOrWhiteSpace(vin))
            return aggregate;

        var aggregateList = await GetAggregatedCompanyData([vin], itemTypes: null);
        return aggregateList.FirstOrDefault() ?? aggregate;
    }

    public async Task<IEnumerable<CompanyDataAggregateModel>> GetAggregatedCompanyData(IEnumerable<string> vins, IEnumerable<string> itemTypes)
    {
        if (vins is null)
            return Enumerable.Empty<CompanyDataAggregateModel>();

        var normalizedInputOrder = vins
            .Select(NormalizeVin)
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .ToList();

        if (normalizedInputOrder.Count == 0)
            return Enumerable.Empty<CompanyDataAggregateModel>();

        var normalizedDistinctVins = normalizedInputOrder
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var timer = Stopwatch.StartNew();
        var requestedItemTypes = NormalizeItemTypes(itemTypes);
        var aggregateMap = normalizedDistinctVins.ToDictionary(
            vinKey => vinKey,
            vinKey => new CompanyDataAggregateModel { VIN = vinKey },
            StringComparer.Ordinal);

        foreach (var vinChunk in Chunk(normalizedDistinctVins, AggregateVinChunkSize))
        {
            var inClause = BuildVinInClause(vinChunk);

            if (ShouldInclude(requestedItemTypes, ModelTypes.VehicleEntry))
                AssignItemsByVin(await GetVehicleEntriesByVinsAsync(inClause), aggregateMap, x => x.VIN, (a, items) => a.VehicleEntries = items);

            if (ShouldInclude(requestedItemTypes, ModelTypes.InitialOfficialVIN))
                AssignItemsByVin(await GetInitialOfficialVINsByVinsAsync(inClause), aggregateMap, x => x.VIN, (a, items) => a.InitialOfficialVINs = items);

            if (ShouldInclude(requestedItemTypes, ModelTypes.InvoiceLaborLine))
                AssignItemsByVin(await GetOrderLaborLinesByVinsAsync(inClause), aggregateMap, x => x.VIN, (a, items) => a.LaborLines = items);

            if (ShouldInclude(requestedItemTypes, ModelTypes.InvoicePartLine))
                AssignItemsByVin(await GetOrderPartLinesByVinsAsync(inClause), aggregateMap, x => x.VIN, (a, items) => a.PartLines = items);

            if (ShouldInclude(requestedItemTypes, ModelTypes.SSCAffectedVIN))
                AssignItemsByVin(await GetSSCAffectedVINsByVinsAsync(inClause), aggregateMap, x => x.VIN, (a, items) => a.SSCAffectedVINs = items);

            if (ShouldInclude(requestedItemTypes, ModelTypes.WarrantyClaim))
                AssignItemsByVin(await GetWarrantyClaimsByVinsAsync(inClause), aggregateMap, x => x.VIN, (a, items) => a.WarrantyClaims = items);

            if (ShouldInclude(requestedItemTypes, ModelTypes.BrokerInitialVehicle))
                AssignItemsByVin(await GetBrokerInitialVehiclesByVinsAsync(inClause), aggregateMap, x => x.VIN, (a, items) => a.BrokerInitialVehicles = items);

            if (ShouldInclude(requestedItemTypes, ModelTypes.BrokerInvoice))
                AssignItemsByVin(await GetBrokerInvoicesByVinsAsync(inClause), aggregateMap, x => x.VIN, (a, items) => a.BrokerInvoices = items);

            if (ShouldInclude(requestedItemTypes, ModelTypes.PaidServiceInvoice))
                AssignItemsByVin(await GetPaidServiceInvoicesByVinsAsync(inClause), aggregateMap, x => x.VIN, (a, items) => a.PaidServiceInvoices = items);

            if (ShouldInclude(requestedItemTypes, ModelTypes.ItemClaim))
                AssignItemsByVin(await GetItemClaimsByVinsAsync(inClause), aggregateMap, x => x.VIN, (a, items) => a.ItemClaims = items);

            if (ShouldInclude(requestedItemTypes, ModelTypes.FreeServiceItemDateShift))
                AssignItemsByVin(await GetFreeServiceItemDateShiftsByVinsAsync(inClause), aggregateMap, x => x.VIN, (a, items) => a.FreeServiceItemDateShifts = items);

            if (ShouldInclude(requestedItemTypes, ModelTypes.FreeServiceItemExcludedVIN))
                AssignItemsByVin(await GetFreeServiceItemExcludedVINsByVinsAsync(inClause), aggregateMap, x => x.VIN, (a, items) => a.FreeServiceItemExcludedVINs = items);

            if (ShouldInclude(requestedItemTypes, ModelTypes.FreeServiceItemValidityOverride))
                AssignItemsByVin(await GetFreeServiceItemValidityOverridesByVinsAsync(inClause), aggregateMap, x => x.VIN, (a, items) => a.FreeServiceItemValidityOverrides = items);

            if (ShouldInclude(requestedItemTypes, ModelTypes.WarrantyDateShift))
                AssignItemsByVin(await GetWarrantyDateShiftsByVinsAsync(inClause), aggregateMap, x => x.VIN, (a, items) => a.WarrantyDateShifts = items);

            if (ShouldInclude(requestedItemTypes, ModelTypes.PaintThicknessInspection))
                AssignItemsByVin(await GetPaintThicknessInspectionsByVinsAsync(inClause), aggregateMap, x => x.VIN, (a, items) => a.PaintThicknessInspections = items);

            if (ShouldInclude(requestedItemTypes, ModelTypes.VehicleAccessory))
                AssignItemsByVin(await GetVehicleAccessoriesByVinsAsync(inClause), aggregateMap, x => x.VIN, (a, items) => a.Accessories = items);

            if (ShouldInclude(requestedItemTypes, ModelTypes.ExtendedWarranty))
                AssignItemsByVin(await GetExtendedWarrantiesByVinsAsync(inClause), aggregateMap, x => x.VIN, (a, items) => a.ExtendedWarrantyEntries = items);

            if (ShouldInclude(requestedItemTypes, ModelTypes.VehicleInspection))
                AssignItemsByVin(await GetVehicleInspectionsByVinsAsync(inClause), aggregateMap, x => x.VIN, (a, items) => a.VehicleInspections = items);

            if (ShouldInclude(requestedItemTypes, ModelTypes.CampaignVinEntry))
                AssignItemsByVin(await GetCampaignVinEntriesByVinsAsync(inClause), aggregateMap, x => x.VIN, (a, items) => a.CampaignVinEntries = items);

            if (ShouldInclude(requestedItemTypes, ModelTypes.VehicleServiceActivation))
                AssignItemsByVin(await GetVehicleServiceActivationsByVinsAsync(inClause), aggregateMap, x => x.VIN, (a, items) => a.VehicleServiceActivations = items);

            if (ShouldInclude(requestedItemTypes, ModelTypes.ManufacturerVehicleRecord))
                AssignItemsByVin(await GetManufacturerVehicleRecordsByVinsAsync(inClause), aggregateMap, x => x.VIN, (a, items) => a.ManufacturerRecords = items);
        }

        timer.Stop();
        Debug.WriteLine($"[DuckDBVehicleLookup] Batched aggregate fetch completed for {normalizedDistinctVins.Count} VIN(s) in {timer.ElapsedMilliseconds} ms.");

        return normalizedInputOrder
            .Distinct(StringComparer.Ordinal)
            .Select(vinKey => aggregateMap[vinKey])
            .ToList();
    }

    public async Task<IEnumerable<CompanyDataAggregateModel>> GetAggregatedCompanyDataForBulkLookupAsync(IEnumerable<string> vins)
    {
        if (vins is null)
            return Enumerable.Empty<CompanyDataAggregateModel>();

        var normalizedInputOrder = vins
            .Select(NormalizeVin)
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .ToList();

        if (normalizedInputOrder.Count == 0)
            return Enumerable.Empty<CompanyDataAggregateModel>();

        var normalizedDistinctVins = normalizedInputOrder
            .Distinct(StringComparer.Ordinal)
            .ToList();

        // Prefetch broker stock for bulk lookup flow so per-VIN sale evaluator calls hit cache.
        _ = await LoadBrokerStocksByVinsAsync(normalizedDistinctVins);

        var timer = Stopwatch.StartNew();
        var aggregateMap = normalizedDistinctVins.ToDictionary(
            vinKey => vinKey,
            vinKey => new CompanyDataAggregateModel { VIN = vinKey },
            StringComparer.Ordinal);

        var inClause = BuildVinInClause(normalizedDistinctVins);

        AssignItemsByVin(await GetVehicleEntriesByVinsAsync(inClause), aggregateMap, x => x.VIN, (a, items) => a.VehicleEntries = items);
        AssignItemsByVin(await GetInitialOfficialVINsByVinsAsync(inClause), aggregateMap, x => x.VIN, (a, items) => a.InitialOfficialVINs = items);
        AssignItemsByVin(await GetOrderLaborLinesByVinsAsync(inClause), aggregateMap, x => x.VIN, (a, items) => a.LaborLines = items);
        AssignItemsByVin(await GetOrderPartLinesByVinsAsync(inClause), aggregateMap, x => x.VIN, (a, items) => a.PartLines = items);
        AssignItemsByVin(await GetSSCAffectedVINsByVinsAsync(inClause), aggregateMap, x => x.VIN, (a, items) => a.SSCAffectedVINs = items);
        AssignItemsByVin(await GetBrokerInitialVehiclesByVinsAsync(inClause), aggregateMap, x => x.VIN, (a, items) => a.BrokerInitialVehicles = items);
        AssignItemsByVin(await GetBrokerInvoicesByVinsAsync(inClause), aggregateMap, x => x.VIN, (a, items) => a.BrokerInvoices = items);
        AssignItemsByVin(await GetWarrantyClaimsByVinsAsync(inClause), aggregateMap, x => x.VIN, (a, items) => a.WarrantyClaims = items);
        AssignItemsByVin(await GetItemClaimsByVinsAsync(inClause), aggregateMap, x => x.VIN, (a, items) => a.ItemClaims = items);
        AssignItemsByVin(await GetPaidServiceInvoicesByVinsAsync(inClause), aggregateMap, x => x.VIN, (a, items) => a.PaidServiceInvoices = items);
        AssignItemsByVin(await GetExtendedWarrantiesByVinsAsync(inClause), aggregateMap, x => x.VIN, (a, items) => a.ExtendedWarrantyEntries = items);
        AssignItemsByVin(await GetPaintThicknessInspectionsByVinsAsync(inClause), aggregateMap, x => x.VIN, (a, items) => a.PaintThicknessInspections = items);
        AssignItemsByVin(await GetVehicleAccessoriesByVinsAsync(inClause), aggregateMap, x => x.VIN, (a, items) => a.Accessories = items);
        AssignItemsByVin(await GetVehicleInspectionsByVinsAsync(inClause), aggregateMap, x => x.VIN, (a, items) => a.VehicleInspections = items);
        AssignItemsByVin(await GetCampaignVinEntriesByVinsAsync(inClause), aggregateMap, x => x.VIN, (a, items) => a.CampaignVinEntries = items);
        AssignItemsByVin(await GetVehicleServiceActivationsByVinsAsync(inClause), aggregateMap, x => x.VIN, (a, items) => a.VehicleServiceActivations = items);
        AssignItemsByVin(await GetFreeServiceItemDateShiftsByVinsAsync(inClause), aggregateMap, x => x.VIN, (a, items) => a.FreeServiceItemDateShifts = items);
        AssignItemsByVin(await GetFreeServiceItemExcludedVINsByVinsAsync(inClause), aggregateMap, x => x.VIN, (a, items) => a.FreeServiceItemExcludedVINs = items);
        AssignItemsByVin(await GetFreeServiceItemValidityOverridesByVinsAsync(inClause), aggregateMap, x => x.VIN, (a, items) => a.FreeServiceItemValidityOverrides = items);
        AssignItemsByVin(await GetWarrantyDateShiftsByVinsAsync(inClause), aggregateMap, x => x.VIN, (a, items) => a.WarrantyDateShifts = items);
        AssignItemsByVin(await GetManufacturerVehicleRecordsByVinsAsync(inClause), aggregateMap, x => x.VIN, (a, items) => a.ManufacturerRecords = items);

        timer.Stop();
        Debug.WriteLine($"[DuckDBVehicleLookup] Bulk-prefetch aggregate fetch completed for {normalizedDistinctVins.Count} VIN(s) in {timer.ElapsedMilliseconds} ms.");

        return normalizedInputOrder
            .Distinct(StringComparer.Ordinal)
            .Select(vinKey => aggregateMap[vinKey])
            .ToList();
    }

    #endregion

    #region Labor Line

    private async Task<List<OrderLaborLineModel>> GetOrderLaborLinesByVinsAsync(string vinInClause)
    {
        return await ExecuteQueryAsync<OrderLaborLineModel>(
            $"SELECT * FROM OrderLaborLine WHERE VIN IN ({vinInClause})");
    }

    #endregion

    #region Part Line

    private async Task<List<OrderPartLineModel>> GetOrderPartLinesByVinsAsync(string vinInClause)
    {
        return await ExecuteQueryAsync<OrderPartLineModel>(
            $"SELECT * FROM OrderPartLine WHERE VIN IN ({vinInClause})");
    }

    #endregion

    #region Vehicle Entry

    private async Task<List<VehicleEntryModel>> GetVehicleEntriesAsync(string vin)
    {
        var inClause = BuildVinInClause([vin]);
        return await GetVehicleEntriesByVinsAsync(inClause);
    }

    private async Task<List<VehicleEntryModel>> GetVehicleEntriesByVinsAsync(string vinInClause)
    {
        var models = await ExecuteQueryAsync<VehicleEntryModel>(
            $"SELECT * FROM VehicleEntry WHERE VIN IN ({vinInClause})");

        foreach (var model in models)
        {
            if (model.CompanyHashID is not null)
                model.CompanyID = hashIdService.Decode(model.CompanyHashID, new ShiftSoftware.ShiftEntity.Model.HashIds.CompanyHashIdConverter());

            if (model.BranchHashID is not null)
                model.BranchID = hashIdService.Decode(model.BranchHashID, new ShiftSoftware.ShiftEntity.Model.HashIds.CompanyBranchHashIdConverter());

            if (model.RegionHashID is not null)
                model.RegionID = hashIdService.Decode(model.RegionHashID, new ShiftSoftware.ShiftEntity.Model.HashIds.RegionHashIdConverter());

            if (model.BrandHashID is not null)
                model.BrandID = hashIdService.Decode(model.BrandHashID, new ShiftSoftware.ShiftEntity.Model.HashIds.BrandHashIdConverter());
        }

        return models;
    }

    #endregion

    #region Initial Official VIN

    private async Task<List<InitialOfficialVINModel>> GetInitialOfficialVINsAsync(string vin)
    {
        var inClause = BuildVinInClause([vin]);
        return await GetInitialOfficialVINsByVinsAsync(inClause);
    }

    private async Task<List<InitialOfficialVINModel>> GetInitialOfficialVINsByVinsAsync(string vinInClause)
    {
        return await ExecuteQueryAsync<InitialOfficialVINModel>(
            $"SELECT * FROM InitialOfficialVIN WHERE VIN IN ({vinInClause})");
    }

    #endregion

    #region SSC Affected VIN

    private async Task<List<SSCAffectedVINModel>> GetSSCAffectedVINsAsync(string vin)
    {
        var inClause = BuildVinInClause([vin]);
        return await GetSSCAffectedVINsByVinsAsync(inClause);
    }

    private async Task<List<SSCAffectedVINModel>> GetSSCAffectedVINsByVinsAsync(string vinInClause)
    {
        return await ExecuteQueryAsync<SSCAffectedVINModel>(
            $"SELECT * FROM SSCAffectedVIN WHERE VIN IN ({vinInClause})");
    }

    #endregion

    #region Warranty Claim

    private async Task<List<WarrantyClaimModel>> GetWarrantyClaimsAsync(string vin)
    {
        var inClause = BuildVinInClause([vin]);
        return await GetWarrantyClaimsByVinsAsync(inClause);
    }

    private async Task<List<WarrantyClaimModel>> GetWarrantyClaimsByVinsAsync(string vinInClause)
    {
        return await ExecuteQueryAsync<WarrantyClaimModel>(
            $"SELECT * FROM WarrantyClaim WHERE VIN IN ({vinInClause}) AND IsDeleted = false");
    }

    #endregion

    #region Item Claim

    private async Task<List<ItemClaimModel>> GetItemClaimsAsync(string vin)
    {
        var inClause = BuildVinInClause([vin]);
        return await GetItemClaimsByVinsAsync(inClause);
    }

    private async Task<List<ItemClaimModel>> GetItemClaimsByVinsAsync(string vinInClause)
    {
        return await ExecuteQueryAsync<ItemClaimModel>(
            $"SELECT * FROM ItemClaim WHERE VIN IN ({vinInClause}) AND IsDeleted = false");
    }

    #endregion

    #region Paid Service Invoice

    private async Task<List<PaidServiceInvoiceModel>> GetPaidServiceInvoicesAsync(string vin)
    {
        var inClause = BuildVinInClause([vin]);
        return await GetPaidServiceInvoicesByVinsAsync(inClause);
    }

    private async Task<List<PaidServiceInvoiceModel>> GetPaidServiceInvoicesByVinsAsync(string vinInClause)
    {
        return await ExecuteQueryAsync<PaidServiceInvoiceModel>(
            $"SELECT * FROM PaidServiceInvoice WHERE VIN IN ({vinInClause}) AND IsDeleted = false");
    }

    #endregion

    #region Extended Warranty

    private async Task<List<ExtendedWarrantyModel>> GetExtendedWarrantiesAsync(string vin)
    {
        var inClause = BuildVinInClause([vin]);
        return await GetExtendedWarrantiesByVinsAsync(inClause);
    }

    private async Task<List<ExtendedWarrantyModel>> GetExtendedWarrantiesByVinsAsync(string vinInClause)
    {
        return await ExecuteQueryAsync<ExtendedWarrantyModel>(
            $"SELECT * FROM ExtendedWarranty WHERE VIN IN ({vinInClause}) AND IsDeleted = false AND IsActive = true");
    }

    #endregion

    #region Paint Thickness Inspection

    private async Task<List<PaintThicknessInspectionModel>> GetPaintThicknessInspectionsAsync(string vin)
    {
        var inClause = BuildVinInClause([vin]);
        return await GetPaintThicknessInspectionsByVinsAsync(inClause);
    }

    private async Task<List<PaintThicknessInspectionModel>> GetPaintThicknessInspectionsByVinsAsync(string vinInClause)
    {
        return await ExecuteQueryAsync<PaintThicknessInspectionModel>(
            $"SELECT * FROM PaintThicknessInspection WHERE VIN IN ({vinInClause})");
    }

    #endregion

    #region Vehicle Accessory

    private async Task<List<VehicleAccessoryModel>> GetVehicleAccessoriesByVinsAsync(string vinInClause)
    {
        return await ExecuteQueryAsync<VehicleAccessoryModel>(
            $"SELECT * FROM VehicleAccessory WHERE VIN IN ({vinInClause})");
    }

    #endregion

    #region Vehicle Inspection

    private async Task<List<VehicleInspectionModel>> GetVehicleInspectionsByVinsAsync(string vinInClause)
    {
        // IsPending is filtered here, not in SQL: a snapshot written before the column existed has no such
        // column (or NULL in it), and the mapper reads both as false.
        var inspections = await ExecuteQueryAsync<VehicleInspectionModel>(
            $"SELECT * FROM VehicleInspection WHERE VIN IN ({vinInClause}) AND IsDeleted = false");

        return inspections.Where(x => !x.IsPending).ToList();
    }

    #endregion

    #region Campaign VIN Entry

    private async Task<List<CampaignVinEntryModel>> GetCampaignVinEntriesByVinsAsync(string vinInClause)
    {
        return await ExecuteQueryAsync<CampaignVinEntryModel>(
            $"SELECT * FROM CampaignVinEntry WHERE VIN IN ({vinInClause}) AND IsDeleted = false");
    }

    #endregion

    #region Vehicle Service Activation

    private async Task<List<VehicleServiceActivation>> GetVehicleServiceActivationsByVinsAsync(string vinInClause)
    {
        return await ExecuteQueryAsync<VehicleServiceActivation>(
            $"SELECT * FROM VehicleServiceActivation WHERE VIN IN ({vinInClause}) AND IsDeleted = false");
    }

    #endregion

    #region Free Service Item Date Shift

    private async Task<List<FreeServiceItemDateShiftModel>> GetFreeServiceItemDateShiftsAsync(string vin)
    {
        var inClause = BuildVinInClause([vin]);
        return await GetFreeServiceItemDateShiftsByVinsAsync(inClause);
    }

    private async Task<List<FreeServiceItemDateShiftModel>> GetFreeServiceItemDateShiftsByVinsAsync(string vinInClause)
    {
        return await ExecuteQueryAsync<FreeServiceItemDateShiftModel>(
            $"SELECT * FROM VehicleFreeServiceShiftDate WHERE VIN IN ({vinInClause}) AND IsDeleted = false");
    }

    #endregion

    #region Free Service Item Excluded VIN

    private async Task<List<FreeServiceItemExcludedVINModel>> GetFreeServiceItemExcludedVINsAsync(string vin)
    {
        var inClause = BuildVinInClause([vin]);
        return await GetFreeServiceItemExcludedVINsByVinsAsync(inClause);
    }

    private async Task<List<FreeServiceItemExcludedVINModel>> GetFreeServiceItemExcludedVINsByVinsAsync(string vinInClause)
    {
        return await ExecuteQueryAsync<FreeServiceItemExcludedVINModel>(
            $"SELECT * FROM VehicleFreeServiceItemExcludedVIN WHERE VIN IN ({vinInClause}) AND IsDeleted = false");
    }

    #endregion

    #region Free Service Item Validity Override

    private async Task<List<FreeServiceItemValidityOverrideModel>> GetFreeServiceItemValidityOverridesByVinsAsync(string vinInClause)
    {
        return await ExecuteQueryAsync<FreeServiceItemValidityOverrideModel>(
            $"SELECT * FROM VehicleFreeServiceItemValidityOverride WHERE VIN IN ({vinInClause}) AND IsDeleted = false");
    }

    #endregion

    #region Warranty Date Shift

    private async Task<List<WarrantyDateShiftModel>> GetWarrantyDateShiftsAsync(string vin)
    {
        var inClause = BuildVinInClause([vin]);
        return await GetWarrantyDateShiftsByVinsAsync(inClause);
    }

    private async Task<List<WarrantyDateShiftModel>> GetWarrantyDateShiftsByVinsAsync(string vinInClause)
    {
        return await ExecuteQueryAsync<WarrantyDateShiftModel>(
            $"SELECT * FROM VehicleWarrantyShiftDate WHERE VIN IN ({vinInClause}) AND IsDeleted = false");
    }

    #endregion

    #region Manufacturer Vehicle Record

    // A host without this table reads no records: the query helper returns an empty list for a missing table.
    private async Task<List<ManufacturerVehicleRecordModel>> GetManufacturerVehicleRecordsByVinsAsync(string vinInClause)
    {
        return await ExecuteQueryAsync<ManufacturerVehicleRecordModel>(
            $"SELECT * FROM ManufacturerVehicleRecord WHERE VIN IN ({vinInClause}) AND IsDeleted = false");
    }

    #endregion

    #region Broker Initial Vehicle

    private async Task<List<BrokerInitialVehicleModel>> GetBrokerInitialVehiclesByVinsAsync(string vinInClause)
    {
        return await ExecuteQueryAsync<BrokerInitialVehicleModel>(
            $"SELECT * FROM BrokerInitialVehicle WHERE VIN IN ({vinInClause}) AND Deleted = false");
    }

    #endregion

    #region Broker Invoice

    private async Task<List<BrokerInvoiceModel>> GetBrokerInvoicesByVinsAsync(string vinInClause)
    {
        return await ExecuteQueryAsync<BrokerInvoiceModel>(
            $"SELECT * FROM BrokerInvoice WHERE VIN IN ({vinInClause}) AND IsDeleted = false");
    }

    #endregion

    #region Service Items

    public async Task<IEnumerable<ServiceItemModel>> GetServiceItemsAsync(bool useCache = true)
    {
        if (!useCache)
            return await ExecuteQueryAsync<ServiceItemModel>("SELECT * FROM ServiceItem");

        lock (serviceItemsCacheLock)
        {
            if (serviceItemsCache is not null && DateTimeOffset.UtcNow < serviceItemsCacheExpiresAt)
            {
                Debug.WriteLine("[DuckDBVehicleLookup] ServiceItem cache hit.");
                return serviceItemsCache;
            }
        }

        var timer = Stopwatch.StartNew();
        var loaded = await ExecuteQueryAsync<ServiceItemModel>("SELECT * FROM ServiceItem");
        timer.Stop();

        lock (serviceItemsCacheLock)
        {
            serviceItemsCache = loaded;
            serviceItemsCacheExpiresAt = DateTimeOffset.UtcNow.Add(ServiceItemCacheTtl);
        }

        Debug.WriteLine($"[DuckDBVehicleLookup] ServiceItem cache miss, loaded {loaded.Count} rows in {timer.ElapsedMilliseconds} ms.");

        return loaded;
    }

    #endregion

    #region Vehicle Models

    public async Task<VehicleModelModel> GetVehicleModelsAsync(string variant, long? brand)
    {
        if (string.IsNullOrWhiteSpace(variant))
            return null;

        variant = variant.Trim();
        var cacheKey = (variant, brand);

        if (vehicleModelCache.TryGetValue(cacheKey, out var cachedModel))
            return cachedModel;

        var items = await ExecuteQueryAsync<VehicleModelModel>(
            $"SELECT * FROM VehicleModel WHERE VariantCode = '{EscapeSql(variant)}' AND BrandID = {brand}");

        var first = items.FirstOrDefault();
        if (first is not null)
            vehicleModelCache[cacheKey] = first;

        return first;
    }

    public async Task<VinModelMappingModel> GetVinModelMappingAsync(string wmi, string vds)
    {
        if (string.IsNullOrWhiteSpace(wmi) || string.IsNullOrWhiteSpace(vds))
            return null;

        var cacheKey = (wmi, vds);

        if (vinModelMappingCache.TryGetValue(cacheKey, out var cachedMapping))
            return cachedMapping;

        var items = await ExecuteQueryAsync<VinModelMappingModel>(
            $"SELECT * FROM VinModelMapping WHERE WMI = '{EscapeSql(wmi)}' AND VDS = '{EscapeSql(vds)}'");

        var first = items.FirstOrDefault();
        if (first is not null)
            vinModelMappingCache[cacheKey] = first;

        return first;
    }

    public async Task<IEnumerable<VehicleModelModel>> GetAllVehicleModelsAsync()
    {
        return await ExecuteQueryAsync<VehicleModelModel>("SELECT * FROM VehicleModel");
    }

    public async Task<IEnumerable<VehicleModelModel>> GetVehicleModelsByKatashikiAsync(string katashiki)
    {
        return await ExecuteQueryAsync<VehicleModelModel>(
            $"SELECT * FROM VehicleModel WHERE Katashiki = '{EscapeSql(katashiki)}'");
    }

    public async Task<IEnumerable<VehicleModelModel>> GetVehicleModelsByVariantAsync(string variant)
    {
        return await ExecuteQueryAsync<VehicleModelModel>(
            $"SELECT * FROM VehicleModel WHERE VariantCode = '{EscapeSql(variant)}'");
    }

    public async Task<IEnumerable<VehicleModelModel>> GetVehicleModelsByVinAsync(string vin)
    {
        var entries = await GetVehicleEntriesAsync(vin);
        var entry = entries.FirstOrDefault();

        if (entry == null || string.IsNullOrWhiteSpace(entry.VariantCode))
            return Enumerable.Empty<VehicleModelModel>();

        return await GetVehicleModelsByVariantAsync(entry.VariantCode);
    }

    #endregion

    #region Colors

    public async Task<ColorModel> GetExteriorColorsAsync(string colorCode, long? brand)
    {
        if (string.IsNullOrWhiteSpace(colorCode))
            return null;

        colorCode = colorCode.Trim();
        var cacheKey = (colorCode, brand);

        if (exteriorColorCache.TryGetValue(cacheKey, out var cachedColor))
            return cachedColor;

        var items = await ExecuteQueryAsync<ColorModel>(
            $"SELECT * FROM ExteriorColor WHERE Code = '{EscapeSql(colorCode)}' AND BrandID = {brand}");

        var first = items.FirstOrDefault();
        if (first is not null)
            exteriorColorCache[cacheKey] = first;

        return first;
    }

    public async Task<ColorModel> GetInteriorColorsAsync(string trimCode, long? brand)
    {
        if (string.IsNullOrWhiteSpace(trimCode))
            return null;

        trimCode = trimCode.Trim();
        var cacheKey = (trimCode, brand);

        if (interiorColorCache.TryGetValue(cacheKey, out var cachedColor))
            return cachedColor;

        var items = await ExecuteQueryAsync<ColorModel>(
            $"SELECT * FROM InteriorColor WHERE Code = '{EscapeSql(trimCode)}' AND BrandID = {brand}");

        var first = items.FirstOrDefault();
        if (first is not null)
            interiorColorCache[cacheKey] = first;

        return first;
    }

    #endregion

    #region Broker

    public async Task<BrokerModel> GetBrokerAsync(string accountNumber, long? companyID)
    {
        var items = await ExecuteQueryAsync<BrokerModel>(
            $"SELECT * FROM Broker WHERE CompanyID = {companyID} AND IsDeleted = false");

        return items.FirstOrDefault(x => x.AccountNumbers != null && x.AccountNumbers.Contains(accountNumber));
    }

    public async Task<BrokerModel> GetBrokerAsync(long id)
    {
        var items = await ExecuteQueryAsync<BrokerModel>(
            $"SELECT * FROM Broker WHERE id = '{id}' AND IsDeleted = false");

        return items.FirstOrDefault();
    }

    #endregion

    #region Broker Stock

    public async Task<IEnumerable<TBP_StockModel>> GetBrokerStockAsync(long? brandId, string vin)
    {
        vin = NormalizeVin(vin);

        if (string.IsNullOrWhiteSpace(vin))
            return Enumerable.Empty<TBP_StockModel>();

        var cacheKey = (brandId, vin);

        if (brokerStockCache.TryGetValue(cacheKey, out var cachedStock))
            return cachedStock;

        if (brokerStockCache.TryGetValue((null, vin), out var cachedByVin))
        {
            var cachedFiltered = brandId is null
                ? cachedByVin
                : cachedByVin.Where(x => x.BrandID == brandId).ToList();

            brokerStockCache[cacheKey] = cachedFiltered;
            return cachedFiltered;
        }

        var loadedByVin = (await LoadBrokerStocksByVinsAsync([vin])).ToList();
        var filteredByBrand = brandId is null
            ? loadedByVin
            : loadedByVin.Where(x => x.BrandID == brandId).ToList();

        brokerStockCache[cacheKey] = filteredByBrand;
        return filteredByBrand;
    }

    private async Task<List<TBP_StockModel>> LoadBrokerStocksByVinsAsync(IEnumerable<string> vins)
    {
        if (vins is null)
            return [];

        var normalizedVins = vins
            .Select(NormalizeVin)
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (normalizedVins.Count == 0)
            return [];

        var missingVins = normalizedVins
            .Where(vinKey => !brokerStockCache.ContainsKey((null, vinKey)))
            .ToList();

        if (missingVins.Count > 0)
        {
            var inClause = BuildVinInClause(missingVins);
            var loadedStocks = await ExecuteQueryAsync<TBP_StockModel>($"SELECT * FROM TBP_BrokerStock WHERE VIN IN ({inClause})");

            var grouped = loadedStocks
                .GroupBy(x => NormalizeVin(x.VIN), StringComparer.Ordinal)
                .Where(x => !string.IsNullOrWhiteSpace(x.Key))
                .ToDictionary(x => x.Key!, x => x.ToList(), StringComparer.Ordinal);

            foreach (var vinKey in missingVins)
            {
                brokerStockCache[(null, vinKey)] = grouped.TryGetValue(vinKey, out var value)
                    ? value
                    : [];
            }
        }

        var result = new List<TBP_StockModel>();

        foreach (var vinKey in normalizedVins)
        {
            if (brokerStockCache.TryGetValue((null, vinKey), out var cachedByVin))
                result.AddRange(cachedByVin);
        }

        return result;
    }

    #endregion

    #region Customer

    public async Task<CustomerModel> GetCustomerAsync(string customerID, long? companyID)
    {
        if (string.IsNullOrWhiteSpace(customerID))
            return null;

        customerID = customerID.Trim();
        var cacheKey = (customerID, companyID);

        if (customerCache.TryGetValue(cacheKey, out var cachedCustomer))
            return cachedCustomer;

        var items = await ExecuteQueryAsync<CustomerModel>(
            $"SELECT * FROM Customer WHERE CustomerID = '{EscapeSql(customerID)}' AND CompanyID = {companyID}");

        var first = items.FirstOrDefault();
        if (first is not null)
            customerCache[cacheKey] = first;

        return first;
    }

    #endregion

    #region Batch Helpers

    private static HashSet<string>? NormalizeItemTypes(IEnumerable<string> itemTypes)
    {
        if (itemTypes is null)
            return null;

        var normalizedValues = itemTypes
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x.Trim())
            .ToList();

        var normalized = new HashSet<string>(normalizedValues, StringComparer.OrdinalIgnoreCase);

        return normalized.Count == 0 ? null : normalized;
    }

    private static bool ShouldInclude(HashSet<string>? requestedItemTypes, string itemType)
    {
        if (requestedItemTypes is null)
            return true;

        return requestedItemTypes.Contains(itemType);
    }

    private static string NormalizeVin(string vin)
    {
        if (string.IsNullOrWhiteSpace(vin))
            return null;

        return new string(vin
            .Trim()
            .Where(ch => !char.IsWhiteSpace(ch))
            .ToArray())
            .ToUpperInvariant();
    }

    private static IEnumerable<List<string>> Chunk(IReadOnlyList<string> items, int size)
    {
        for (var i = 0; i < items.Count; i += size)
            yield return items.Skip(i).Take(size).ToList();
    }

    private static string BuildVinInClause(IEnumerable<string> vins)
    {
        return string.Join(
            ",",
            vins
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .Select(v => $"'{EscapeSql(v)}'"));
    }

    private static void AssignItemsByVin<T>(
        IEnumerable<T> items,
        Dictionary<string, CompanyDataAggregateModel> aggregateMap,
        Func<T, string> vinSelector,
        Action<CompanyDataAggregateModel, List<T>> assigner)
    {
        var grouped = items
            .Where(x => x is not null)
            .GroupBy(x => NormalizeVin(vinSelector(x)), StringComparer.Ordinal);

        foreach (var group in grouped)
        {
            if (string.IsNullOrWhiteSpace(group.Key))
                continue;

            if (!aggregateMap.TryGetValue(group.Key, out var aggregate))
                continue;

            assigner(aggregate, group.ToList());
        }
    }

    #endregion

    #region Generic DuckDB Query Helper

    private async Task<List<T>> ExecuteQueryAsync<T>(string sql) where T : new()
    {
        var results = new List<T>();

        try
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = sql;
            using var reader = await cmd.ExecuteReaderAsync();

            var columnMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < reader.FieldCount; i++)
                columnMap[reader.GetName(i)] = i;

            var properties = typeof(T).GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(p => p.CanWrite)
                .ToArray();

            while (await reader.ReadAsync())
            {
                var model = new T();

                foreach (var prop in properties)
                {
                    if (!columnMap.TryGetValue(prop.Name, out var ordinal))
                        continue;
                    if (reader.IsDBNull(ordinal))
                        continue;

                    try
                    {
                        var value = ReadPropertyValue(reader, ordinal, prop.PropertyType);
                        if (value != null)
                            prop.SetValue(model, value);
                    }
                    catch
                    {
                    }
                }

                results.Add(model);
            }
        }
        catch
        {
        }

        return results;
    }

    private static object ReadPropertyValue(DbDataReader reader, int ordinal, Type targetType)
    {
        var underlyingType = Nullable.GetUnderlyingType(targetType) ?? targetType;

        if (underlyingType == typeof(string))
            return reader.GetValue(ordinal)?.ToString();

        if (underlyingType == typeof(bool))
            return reader.GetBoolean(ordinal);

        if (underlyingType == typeof(int))
            return Convert.ToInt32(reader.GetValue(ordinal));

        if (underlyingType == typeof(long))
            return Convert.ToInt64(reader.GetValue(ordinal));

        if (underlyingType == typeof(decimal))
            return DecimalConversion.ToDecimal(reader.GetValue(ordinal));

        if (underlyingType == typeof(double))
            return Convert.ToDouble(reader.GetValue(ordinal));

        if (underlyingType == typeof(float))
            return Convert.ToSingle(reader.GetValue(ordinal));

        if (underlyingType == typeof(DateTime))
            return reader.GetDateTime(ordinal);

        if (underlyingType == typeof(DateTimeOffset))
        {
            var val = reader.GetValue(ordinal);
            if (val is DateTimeOffset dto) return dto;
            // A TIMESTAMPTZ cell comes back as its UTC wall-clock with no kind; read it as UTC so the
            // instant does not move with the host's time zone (it never did in production, which runs
            // in UTC; it did on every developer machine).
            if (val is DateTime dt) return new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc));
            return DateTimeOffset.Parse(val.ToString(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal);
        }

        if (underlyingType == typeof(Guid))
        {
            var val = reader.GetValue(ordinal);
            if (val is Guid g) return g;
            return Guid.Parse(val.ToString());
        }

        if (underlyingType.IsEnum)
            return Enum.ToObject(underlyingType, Convert.ToInt32(reader.GetValue(ordinal)));

        if (underlyingType == typeof(IEnumerable<ShiftSoftware.ADP.Models.Vehicle.EligibilityConditionModel>))
            return ShiftSoftware.ADP.Lookup.Services.DuckDB.EligibilityConditionJsonCell.Read(reader.GetValue(ordinal)?.ToString());
        if (IsComplexType(underlyingType))
        {
            var jsonString = reader.GetString(ordinal);
            return JsonSerializer.Deserialize(jsonString, targetType);
        }

        return reader.GetValue(ordinal);
    }

    private static bool IsComplexType(Type type)
    {
        return (type.IsClass && type != typeof(string) && type != typeof(byte[]))
            || type.IsInterface
            || (type.IsValueType && !type.IsPrimitive && !type.IsEnum && type.Namespace != "System");
    }

    private static string EscapeSql(string value)
    {
        return value?.Replace("'", "''");
    }

    #endregion
}
