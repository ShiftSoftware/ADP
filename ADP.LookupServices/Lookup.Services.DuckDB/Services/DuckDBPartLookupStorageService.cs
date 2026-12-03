using DuckDB.NET.Data;
using ShiftSoftware.ADP.Lookup.Services.DTOsAndModels.Part;
using ShiftSoftware.ADP.Lookup.Services.DuckDB.Parts;
using ShiftSoftware.ADP.Lookup.Services.DuckDB.Streaming;
using ShiftSoftware.ADP.Models.Part;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace ShiftSoftware.ADP.Lookup.Services.Services;

/// <summary>
/// The part lookup's DuckDB storage over a <see cref="PartLookupStore"/>. It returns what the Cosmos
/// storage returns for the same records: a part's catalog, stock and dead-stock rows, matched on
/// <c>PartNumber</c> equal to the requested part number upper-cased (the Cosmos query's match), and
/// null for a part with no row at all. Many parts are read with one query per table for every
/// <see cref="ChunkSize"/> part numbers. Each read opens its own connection, so one instance may be
/// shared.
/// </summary>
public sealed class DuckDBPartLookupStorageService(PartLookupStore store, LookupOptions options = null) : IPartLookupStorageService
{
    /// <summary>Part numbers per query.</summary>
    public const int ChunkSize = 500;

    public async Task<PartAggregateCosmosModel> GetAggregatePartAsync(string partNumber)
    {
        if (string.IsNullOrWhiteSpace(partNumber))
            return null;
        var found = await GetAggregatePartsAsync([partNumber]);
        return found.TryGetValue(partNumber, out var aggregate) ? aggregate : null;
    }

    public Task<IReadOnlyDictionary<string, PartAggregateCosmosModel>> GetAggregatePartsAsync(IEnumerable<string> partNumbers)
    {
        var requested = (partNumbers ?? [])
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var result = new Dictionary<string, PartAggregateCosmosModel>(StringComparer.Ordinal);
        if (requested.Count == 0)
            return Task.FromResult<IReadOnlyDictionary<string, PartAggregateCosmosModel>>(result);

        var keys = requested.Select(StorageKey).Distinct(StringComparer.Ordinal).ToList();
        var catalog = new Dictionary<string, List<CatalogPartModel>>(StringComparer.Ordinal);
        var stock = new Dictionary<string, List<StockPartModel>>(StringComparer.Ordinal);
        var deadStock = new Dictionary<string, List<CompanyDeadStockPartModel>>(StringComparer.Ordinal);

        using (var connection = new DuckDBConnection(store.ConnectionString))
        {
            connection.Open();
            foreach (var chunk in keys.Chunk(ChunkSize))
            {
                var inList = string.Join(", ", chunk.Select(key => $"'{key.Replace("'", "''")}'"));
                Read<CatalogPartModel>(connection, store.CatalogParts, inList, "\"PartNumber\"", catalog, x => x.PartNumber, Normalize);
                Read<StockPartModel>(connection, store.StockParts, inList, "\"PartNumber\", \"Location\"", stock, x => x.PartNumber, Normalize);
                Read<CompanyDeadStockPartModel>(connection, store.DeadStockParts, inList, "\"PartNumber\", \"Location\"", deadStock, x => x.PartNumber, Normalize);
            }
        }

        foreach (var partNumber in requested)
        {
            var key = StorageKey(partNumber);
            var catalogParts = catalog.GetValueOrDefault(key) ?? [];
            var stockParts = stock.GetValueOrDefault(key) ?? [];
            var deadStockParts = deadStock.GetValueOrDefault(key) ?? [];

            // The Cosmos storage returns null when the part has no document of any type.
            if (catalogParts.Count == 0 && stockParts.Count == 0 && deadStockParts.Count == 0)
                continue;

            result[partNumber] = new PartAggregateCosmosModel
            {
                StockParts = stockParts,
                CatalogParts = options?.CatalogPartShouldComeFromStock == true
                    ? stockParts.Select(x => x.CatalogPart).ToList()
                    : catalogParts,
                CompanyDeadStockParts = deadStockParts,
            };
        }

        return Task.FromResult<IReadOnlyDictionary<string, PartAggregateCosmosModel>>(result);
    }

    /// <summary>The Cosmos query's match: <c>c.PartNumber = @partNumber.ToUpper()</c>.</summary>
    private static string StorageKey(string partNumber) => partNumber.ToUpperInvariant();

    private void Read<T>(DuckDBConnection connection, string relation, string inList, string orderBy,
        Dictionary<string, List<T>> into, Func<T, string> partNumberOf, Action<T> normalize)
        where T : new()
    {
        if (relation is null)
            return;

        var live = store.LiveRows is null ? "" : $" AND ({store.LiveRows})";
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT * FROM {relation} WHERE \"PartNumber\" IN ({inList}){live} ORDER BY {orderBy}";
        using var reader = command.ExecuteReader();
        var mapper = DuckDBModelMapper<T>.For(reader);
        while (reader.Read())
        {
            var row = mapper.Read(reader);
            normalize(row);
            var partNumber = partNumberOf(row);
            if (partNumber is null)
                continue;
            if (!into.TryGetValue(partNumber, out var rows))
                into[partNumber] = rows = new List<T>();
            rows.Add(row);
        }
    }

    // A typed serving table stores decimals at a fixed scale (DECIMAL(18,6) hands back 12.500000 for
    // 12.5). Strip the trailing zeros so the result carries the number Cosmos carries.
    private static decimal? Normalize(decimal? value) => value is null ? null : value.Value / 1.000000000000000000000000000000000m;
    private static decimal Normalize(decimal value) => value / 1.000000000000000000000000000000000m;

    private static void Normalize(CatalogPartModel part)
    {
        part.DistributorPurchasePrice = Normalize(part.DistributorPurchasePrice);
        part.Length = Normalize(part.Length);
        part.Width = Normalize(part.Width);
        part.Height = Normalize(part.Height);
#pragma warning disable CS0618 // the obsolete dimensions are still read as the lookup's fallback
        part.Dimension1 = Normalize(part.Dimension1);
        part.Dimension2 = Normalize(part.Dimension2);
        part.Dimension3 = Normalize(part.Dimension3);
#pragma warning restore CS0618
        part.NetWeight = Normalize(part.NetWeight);
        part.CubicMeasure = Normalize(part.CubicMeasure);
        part.GrossWeight = Normalize(part.GrossWeight);
        part.SupersededTo ??= [];
        part.SupersededFrom ??= [];
        part.CountryData ??= [];
        foreach (var region in part.CountryData.SelectMany(country => country?.RegionPrices ?? []))
        {
            if (region is null)
                continue;
            region.RetailPrice = Normalize(region.RetailPrice);
            region.PurchasePrice = Normalize(region.PurchasePrice);
            region.WarrantyPrice = Normalize(region.WarrantyPrice);
        }
    }

    private static void Normalize(StockPartModel part)
    {
        part.AvailableQuantity = Normalize(part.AvailableQuantity);
        part.OnHandQuantity = Normalize(part.OnHandQuantity);
        part.OnOrderQauntity = Normalize(part.OnOrderQauntity);
        if (part.CatalogPart is not null)
            Normalize(part.CatalogPart);
    }

    private static void Normalize(CompanyDeadStockPartModel part) =>
        part.AvailableQuantity = Normalize(part.AvailableQuantity);
}
