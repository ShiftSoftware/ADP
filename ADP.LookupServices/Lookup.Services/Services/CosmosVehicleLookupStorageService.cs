using Microsoft.Azure.Cosmos;
using Microsoft.Azure.Cosmos.Linq;
using Newtonsoft.Json.Linq;
using ShiftSoftware.ADP.Lookup.Services.Aggregate;
using ShiftSoftware.ADP.Lookup.Services.Extensions;
using ShiftSoftware.ADP.Models;
using ShiftSoftware.ADP.Models.Customer;
using ShiftSoftware.ADP.Models.Part;
using ShiftSoftware.ADP.Models.Service;
using ShiftSoftware.ADP.Models.TBP;
using ShiftSoftware.ADP.Models.Vehicle;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace ShiftSoftware.ADP.Lookup.Services.Services;

public class CosmosVehicleLookupStorageService : IVehicleLookupStorageService
{
    private readonly LookUpCosmosClient client;
    private readonly List<Task> tasks = new List<Task>();

    public CosmosVehicleLookupStorageService(LookUpCosmosClient client)
    {
        this.client = client;
    }

    private async Task<List<dynamic>> GetLookupItems(string vin)
    {
        if (string.IsNullOrWhiteSpace(vin))
            return new();

        var container = client.GetContainer(
            ShiftSoftware.ADP.Models.Constants.NoSQLConstants.Databases.CompanyData,
            ShiftSoftware.ADP.Models.Constants.NoSQLConstants.Containers.Vehicles
        );

        var query = new QueryDefinition("SELECT * FROM c WHERE c.VIN = @vin");
        query.WithParameter("@vin", vin);

        var iterator = container.GetItemQueryIterator<dynamic>(query);

        var items = new List<dynamic>();

        while (iterator.HasMoreResults)
        {
            var response = await iterator.ReadNextAsync();
            items.AddRange(response);
        }

        return items;
    }

    private async Task<List<dynamic>> GetLookupItems(IEnumerable<string> vins, IEnumerable<string> itemTypes)
    {
        if (vins == null || !vins.Any())
            return new List<dynamic>();

        if (vins.Count() > 100)
            throw new Exception("Can't lookup more than 100 VINs at a time.");

        vins = vins.Select(x => x?.Trim()?.ToUpper());

        var container = client.GetContainer(
            ShiftSoftware.ADP.Models.Constants.NoSQLConstants.Databases.CompanyData,
            ShiftSoftware.ADP.Models.Constants.NoSQLConstants.Containers.Vehicles
        );

        var query = new QueryDefinition($"SELECT * FROM c WHERE ARRAY_CONTAINS(@vins, c.VIN) AND ARRAY_CONTAINS(@itemTypes, c.ItemType)")
            .WithParameter("@vins", vins)
            .WithParameter("@itemTypes", itemTypes);

        var iterator = container.GetItemQueryIterator<dynamic>(query);

        var items = new List<dynamic>();

        while (iterator.HasMoreResults)
            items.AddRange(await iterator.ReadNextAsync());

        return items;
    }

    public async Task<CompanyDataAggregateModel> GetAggregatedCompanyData(string vin)
    {
        vin = vin?.Trim()?.ToUpper();

        var items = await GetLookupItems(vin);

        var aggregate = ConvertDynamicListItemsToCompanyData(items);

        aggregate.VIN = vin;

        return aggregate;
    }

    public async Task<IEnumerable<CompanyDataAggregateModel>> GetAggregatedCompanyData(IEnumerable<string> vins, IEnumerable<string> itemTypes)
    {
        var items = await GetLookupItems(vins, itemTypes);

        var groupedItems = items.GroupBy(x => x.VIN.ToString().Trim().ToUpper());

        return groupedItems.Select(g =>
        {
            var aggregate = ConvertDynamicListItemsToCompanyData(g.ToList());
            aggregate.VIN = g.Key;
            return aggregate;
        });
    }

    public Task<IEnumerable<CompanyDataAggregateModel>> GetAggregatedCompanyDataForBulkLookupAsync(IEnumerable<string> vins)
    {
        throw new NotImplementedException("Bulk VIN aggregate prefetch is implemented only for DuckDB storage.");
    }

    internal static CompanyDataAggregateModel ConvertDynamicListItemsToCompanyData(List<dynamic> items)
    {
        var companyData = new CompanyDataAggregateModel();

        companyData.VehicleInspections = items.Where(x => x.ItemType.ToString() == ModelTypes.VehicleInspection)
            .Select(x => ((JObject)x).ToModel<VehicleInspectionModel>())
            .Where(x => !(x?.IsDeleted ?? false) && !(x?.IsPending ?? false))
            .ToList();

        companyData.CampaignVinEntries = items.Where(x => x.ItemType.ToString() == ModelTypes.CampaignVinEntry)
            .Select(x => ((JObject)x).ToModel<CampaignVinEntryModel>())
            .Where(x => !(x?.IsDeleted ?? false))
            .ToList();

        companyData.VehicleServiceActivations = items.Where(x => x.ItemType.ToString() == ModelTypes.VehicleServiceActivation)
            .Select(x => ((JObject)x).ToModel<VehicleServiceActivation>())
            .Where(x => !(x?.IsDeleted ?? false))
            .ToList();

        companyData.VehicleEntries = items.Where(x => x.ItemType.ToString() == ModelTypes.VehicleEntry)
            .Select(x => ((JObject)x).ToModel<VehicleEntryModel>()).ToList();

        companyData.InitialOfficialVINs = items.Where(x => x.ItemType.ToString() == ModelTypes.InitialOfficialVIN)
            .Select(x => ((JObject)x).ToModel<InitialOfficialVINModel>()).ToList();

        companyData.LaborLines = items.Where(x => x.ItemType.ToString() == ModelTypes.InvoiceLaborLine)
            .Select(x => ((JObject)x).ToModel<OrderLaborLineModel>()).ToList();

        companyData.PartLines = items.Where(x => x.ItemType.ToString() == ModelTypes.InvoicePartLine)
            .Select(x => ((JObject)x).ToModel<OrderPartLineModel>()).ToList();

        companyData.SSCAffectedVINs = items.Where(x => x.ItemType.ToString() == ModelTypes.SSCAffectedVIN)
            .Select(x => ((JObject)x).ToModel<SSCAffectedVINModel>()).ToList();

        companyData.WarrantyClaims = items.Where(x => x.ItemType.ToString() == ModelTypes.WarrantyClaim)
            .Select(x => ((JObject)x).ToModel<WarrantyClaimModel>())
            .Where(x => !(x?.IsDeleted ?? false)).ToList();

        companyData.BrokerInitialVehicles = items.Where(x => x.ItemType.ToString() == ModelTypes.BrokerInitialVehicle)
            .Select(x => ((JObject)x).ToModel<BrokerInitialVehicleModel>())
            .Where(x => !(x?.Deleted ?? false)).ToList();

        companyData.BrokerInvoices = items.Where(x => x.ItemType.ToString() == ModelTypes.BrokerInvoice)
            .Select(x => ((JObject)x).ToModel<BrokerInvoiceModel>())
            .Where(x => !(x?.IsDeleted ?? false)).ToList();

        companyData.PaidServiceInvoices = items.Where(x => x.ItemType.ToString() == ModelTypes.PaidServiceInvoice)
            .Select(x => ((JObject)x).ToModel<PaidServiceInvoiceModel>())
            .Where(x => !(x?.IsDeleted ?? false)).ToList();

        companyData.ItemClaims = items.Where(x => x.ItemType.ToString() == ModelTypes.ItemClaim)
            .Select(x => ((JObject)x).ToModel<ItemClaimModel>())
            .Where(x => !(x?.IsDeleted ?? false)).ToList();

        companyData.FreeServiceItemExcludedVINs = items.Where(x => x.ItemType.ToString() == ModelTypes.FreeServiceItemExcludedVIN)
            .Select(x => ((JObject)x).ToModel<FreeServiceItemExcludedVINModel>())
            .Where(x => !(x?.IsDeleted ?? false)).ToList();

        companyData.FreeServiceItemDateShifts = items.Where(x => x.ItemType.ToString() == ModelTypes.FreeServiceItemDateShift)
            .Select(x => ((JObject)x).ToModel<FreeServiceItemDateShiftModel>())
            .Where(x => !(x?.IsDeleted ?? false)).ToList();

        companyData.FreeServiceItemValidityOverrides = items.Where(x => x.ItemType.ToString() == ModelTypes.FreeServiceItemValidityOverride)
            .Select(x => ((JObject)x).ToModel<FreeServiceItemValidityOverrideModel>())
            .Where(x => !(x?.IsDeleted ?? false)).ToList();

        companyData.PaintThicknessInspections = items.Where(x => x.ItemType.ToString() == ModelTypes.PaintThicknessInspection)
            .Select(x => ((JObject)x).ToModel<PaintThicknessInspectionModel>());

        companyData.WarrantyDateShifts = items.Where(x => x.ItemType.ToString() == ModelTypes.WarrantyDateShift)
            .Select(x => ((JObject)x).ToModel<WarrantyDateShiftModel>())
            .Where(x => !(x?.IsDeleted ?? false)).ToList();

        companyData.Accessories = items.Where(x => x.ItemType.ToString() == ModelTypes.VehicleAccessory)
            .Select(x => ((JObject)x).ToModel<VehicleAccessoryModel>()).ToList();

        companyData.ExtendedWarrantyEntries = items.Where(x => x.ItemType.ToString() == ModelTypes.ExtendedWarranty)
            .Select(x => ((JObject)x).ToModel<ExtendedWarrantyModel>())
            .Where(x => !(x?.IsDeleted ?? false) && (x?.IsActive ?? false)).ToList();

        companyData.ManufacturerRecords = items.Where(x => x.ItemType.ToString() == ModelTypes.ManufacturerVehicleRecord)
            .Select(x => ((JObject)x).ToModel<ManufacturerVehicleRecordModel>())
            .Where(x => !(x?.IsDeleted ?? false)).ToList();

        return companyData;
    }

    public async Task<VehicleModelModel> GetVehicleModelsAsync(string variant, long? brand)
    {
        if (string.IsNullOrWhiteSpace(variant))
            return null;

        try
        {
            var container = client.GetContainer(
            ShiftSoftware.ADP.Models.Constants.NoSQLConstants.Databases.CompanyData,
            ShiftSoftware.ADP.Models.Constants.NoSQLConstants.Containers.VehicleModels
        );

            var pb = new PartitionKeyBuilder();
            pb.Add(variant).Add((int)brand);
            var response = await container.ReadItemAsync<VehicleModelModel>(variant, pb.Build());

            if (response.StatusCode == System.Net.HttpStatusCode.OK)
                return response.Resource;
        }
        catch
        {

        }

        return null;
    }

    public async Task<VinModelMappingModel> GetVinModelMappingAsync(string wmi, string vds)
    {
        if (string.IsNullOrWhiteSpace(wmi) || string.IsNullOrWhiteSpace(vds))
            return null;

        try
        {
            var container = client.GetContainer(
                ShiftSoftware.ADP.Models.Constants.NoSQLConstants.Databases.CompanyData,
                ShiftSoftware.ADP.Models.Constants.NoSQLConstants.Containers.VinModelMappings
            );

            var response = await container.ReadItemAsync<VinModelMappingModel>(vds, new PartitionKey(wmi));

            if (response.StatusCode == System.Net.HttpStatusCode.OK)
                return response.Resource;
        }
        catch
        {
        }

        return null;
    }

    public async Task<ColorModel> GetExteriorColorsAsync(string colorCode, long? brand)
    {
        if (string.IsNullOrWhiteSpace(colorCode))
            return null;

        try
        {
            var container = client.GetContainer(
            ShiftSoftware.ADP.Models.Constants.NoSQLConstants.Databases.CompanyData,
            ShiftSoftware.ADP.Models.Constants.NoSQLConstants.Containers.ExteriorColors
        );

            var pb = new PartitionKeyBuilder();
            pb.Add(colorCode).Add((int)brand);
            var response = await container.ReadItemAsync<ColorModel>(colorCode, pb.Build());

            if (response.StatusCode == System.Net.HttpStatusCode.OK)
                return response.Resource;
        }
        catch
        {
        }

        return null;
    }

    public async Task<ColorModel> GetInteriorColorsAsync(string trimCode, long? brand)
    {
        if (string.IsNullOrWhiteSpace(trimCode))
            return null;

        try
        {
            var container = client.GetContainer(
            ShiftSoftware.ADP.Models.Constants.NoSQLConstants.Databases.CompanyData,
            ShiftSoftware.ADP.Models.Constants.NoSQLConstants.Containers.InteriorColors
        );

            var pb = new PartitionKeyBuilder();
            pb.Add(trimCode).Add((int)brand);
            var response = await container.ReadItemAsync<ColorModel>(trimCode, pb.Build());

            if (response.StatusCode == System.Net.HttpStatusCode.OK)
                return response.Resource;
        }
        catch
        {
        }

        return null;
    }

    public async Task<BrokerModel> GetBrokerAsync(string accountNumber, long? companyID)
    {
        var container = client.GetContainer(
            ShiftSoftware.ADP.Models.Constants.NoSQLConstants.Databases.CompanyData,
            ShiftSoftware.ADP.Models.Constants.NoSQLConstants.Containers.Brokers
        );

        var queryable = container.GetItemLinqQueryable<BrokerModel>(true)
            .Where(x => !x.IsDeleted && x.AccountNumbers.Contains(accountNumber) && x.CompanyID == companyID);

        var iterator = queryable.ToFeedIterator();
        var items = new List<BrokerModel>();

        while (iterator.HasMoreResults)
        {
            var response = await iterator.ReadNextAsync();
            items.AddRange(response);
        }

        return items.FirstOrDefault();
    }

    public async Task<BrokerModel> GetBrokerAsync(long id)
    {
        var container = client.GetContainer(
            ShiftSoftware.ADP.Models.Constants.NoSQLConstants.Databases.CompanyData,
            ShiftSoftware.ADP.Models.Constants.NoSQLConstants.Containers.Brokers
        );

        var queryable = container.GetItemLinqQueryable<BrokerModel>(true)
            .Where(x => !x.IsDeleted && x.id == id.ToString());

        var iterator = queryable.ToFeedIterator();
        var items = new List<BrokerModel>();

        while (iterator.HasMoreResults)
        {
            var response = await iterator.ReadNextAsync();
            items.AddRange(response);
        }

        return items.FirstOrDefault();
    }

    public async Task<IEnumerable<TBP_StockModel>> GetBrokerStockAsync(long? brandId, string vin)
    {
        vin = vin?.Trim()?.ToUpperInvariant();

        if (string.IsNullOrWhiteSpace(vin))
            return Enumerable.Empty<TBP_StockModel>();

        var container = client.GetContainer(
            ShiftSoftware.ADP.Models.Constants.NoSQLConstants.Databases.TBP,
            ShiftSoftware.ADP.Models.Constants.NoSQLConstants.Containers.TBP_BrokerStock
        );

        var queryable = container.GetItemLinqQueryable<TBP_StockModel>(true)
            .Where(x => x.VIN == vin);

        if (brandId is not null)
            queryable = queryable.Where(x => x.BrandID == brandId);

        var iterator = queryable.ToFeedIterator();
        
        var items = new List<TBP_StockModel>();

        while (iterator.HasMoreResults)
        {
            var response = await iterator.ReadNextAsync();
            items.AddRange(response);
        }

        return items;
    }

    public async Task<IEnumerable<ServiceItemModel>> GetServiceItemsAsync(bool useCache = true)
    {
        //if (invoiceDate is null)
        //    return null;


        var container = client.GetContainer(
            ShiftSoftware.ADP.Models.Constants.NoSQLConstants.Databases.Services,
            ShiftSoftware.ADP.Models.Constants.NoSQLConstants.Containers.ServiceItems
        );

        var queryable = container.GetItemLinqQueryable<ServiceItemModel>(true);
            //.Where(x => !x.Deleted.HasValue || x.Deleted == false)
            //.Where(x => invoiceDate >= x.PublishDate && invoiceDate <= x.ExpireDate)
            //.Where(x => x.ModelCosts.Count() == 0
            //    || x.ModelCosts.Any(a =>
            //    (katashiki.StartsWith(a.Katashiki) && a.Katashiki.Trim() != string.Empty)
            //    || (variant.StartsWith(a.Variant) && a.Variant.Trim() != string.Empty)))
            //.Where(x => !x.ArchivedVersion.HasValue || x.ArchivedVersion == false || x.ArchivedVersion == null)
            //.Where(x => x.Brands.Any(a => a == brand))

        var iterator = queryable.ToFeedIterator();
        var items = new List<ServiceItemModel>();

        while (iterator.HasMoreResults)
            items.AddRange(await iterator.ReadNextAsync());

        return items;
    }

    public async Task<IEnumerable<VehicleModelModel>> GetAllVehicleModelsAsync()
    {
        var container = client.GetContainer(
            ShiftSoftware.ADP.Models.Constants.NoSQLConstants.Databases.CompanyData,
            ShiftSoftware.ADP.Models.Constants.NoSQLConstants.Containers.VehicleModels
        );

        var queryable = container.GetItemLinqQueryable<VehicleModelModel>(true);

        var iterator = queryable.ToFeedIterator();

        var items = new List<VehicleModelModel>();

        while (iterator.HasMoreResults)
            items.AddRange(await iterator.ReadNextAsync());

        return items;
    }

    public async Task<IEnumerable<VehicleModelModel>> GetVehicleModelsByKatashikiAsync(string katashiki)
    {
        var container = client.GetContainer(
            ShiftSoftware.ADP.Models.Constants.NoSQLConstants.Databases.CompanyData,
            ShiftSoftware.ADP.Models.Constants.NoSQLConstants.Containers.VehicleModels
        );

        var queryable = container.GetItemLinqQueryable<VehicleModelModel>(true)
            .Where(x => x.Katashiki == katashiki);

        var iterator = queryable.ToFeedIterator();

        var items = new List<VehicleModelModel>();

        while (iterator.HasMoreResults)
            items.AddRange(await iterator.ReadNextAsync());

        return items;
    }

    public async Task<IEnumerable<VehicleModelModel>> GetVehicleModelsByVariantAsync(string variant)
    {
        var container = client.GetContainer(
            ShiftSoftware.ADP.Models.Constants.NoSQLConstants.Databases.CompanyData,
            ShiftSoftware.ADP.Models.Constants.NoSQLConstants.Containers.VehicleModels
        );

        var queryable = container.GetItemLinqQueryable<VehicleModelModel>(true)
            .Where(x => x.VariantCode == variant);

        var iterator = queryable.ToFeedIterator();

        var items = new List<VehicleModelModel>();

        while (iterator.HasMoreResults)
            items.AddRange(await iterator.ReadNextAsync());

        return items;
    }

    public async Task<IEnumerable<VehicleModelModel>> GetVehicleModelsByVinAsync(string vin)
    {
        var companyDataContainer = client.GetContainer(
            ShiftSoftware.ADP.Models.Constants.NoSQLConstants.Databases.CompanyData,
            ShiftSoftware.ADP.Models.Constants.NoSQLConstants.Containers.Vehicles
        );

        var vsQuery = companyDataContainer.GetItemLinqQueryable<VehicleEntryModel>(true)
            .Where(x => x.ItemType == new VehicleEntryModel().ItemType)
            .Where(x => x.VIN == vin);

        var vsIterator = vsQuery.ToFeedIterator();
        var vs = new VehicleEntryModel();

        if (vsIterator.HasMoreResults)
            vs = (await vsIterator.ReadNextAsync()).FirstOrDefault();

        return await GetVehicleModelsByVariantAsync(vs.VariantCode);
    }

    public async Task<CustomerModel> GetCustomerAsync(string customerID, long? companyID)
    {
        if (string.IsNullOrWhiteSpace(customerID))
            return null;

        var container = client.GetContainer(
            ShiftSoftware.ADP.Models.Constants.NoSQLConstants.Databases.Customers,
            ShiftSoftware.ADP.Models.Constants.NoSQLConstants.Containers.Customers_Customers
        );

        var queryable = container.GetItemLinqQueryable<CustomerModel>(true)
            .Where(x => x.CustomerID == customerID && x.CompanyID == companyID && x.ItemType == ModelTypes.DealerCustomer);

        var iterator = queryable.ToFeedIterator();
        var items = new List<CustomerModel>();

        while (iterator.HasMoreResults)
        {
            var response = await iterator.ReadNextAsync();
            items.AddRange(response);
        }

        return items.FirstOrDefault();
    }
}
