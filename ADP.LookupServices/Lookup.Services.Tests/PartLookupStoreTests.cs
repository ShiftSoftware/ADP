using System.Text.Json;
using System.Text.Json.Serialization;
using DuckDB.NET.Data;
using ShiftSoftware.ADP.Hawta;
using ShiftSoftware.ADP.Lookup.Services.DTOsAndModels.Part;
using ShiftSoftware.ADP.Lookup.Services.DuckDB.Parts;
using ShiftSoftware.ADP.Lookup.Services.Services;
using Xunit;

namespace ShiftSoftware.ADP.Lookup.Services.Tests;

/// <summary>
/// The DuckDB part storage's contract: over a Hawta store or a Hawta published set it returns what
/// the Cosmos storage returns for the same records. A part is matched on its part number
/// upper-cased, only live rows count, a part with no live row is not found, decimals come back
/// without the serving table's scale, and a part table the store does not carry is a loud failure
/// naming it.
/// </summary>
public sealed class PartLookupStoreTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "part-lookup-store-tests", Guid.NewGuid().ToString("N"));
    private readonly string storePath;

    // The serving tables a Hawta host types from CatalogPartModel and StockPartModel: complex members
    // as JSON text, decimals as DECIMAL(18,6), with Hawta's bookkeeping.
    private const string Bookkeeping = "\"_Deleted\" BOOLEAN, \"_ChangeSequence\" BIGINT";

    private const string P1CountryData =
        """[{"CountryID":3,"CountryHashID":null,"HSCode":"8708","RegionPrices":[{"RegionID":4,"RegionHashID":null,"RetailPrice":673392.857142857,"PurchasePrice":500000,"WarrantyPrice":450000.5,"RetailUnitPrices":null}]},{"CountryID":4,"CountryHashID":null,"HSCode":null,"RegionPrices":[{"RegionID":6,"RegionHashID":null,"RetailPrice":12.5,"PurchasePrice":10,"WarrantyPrice":9.75,"RetailUnitPrices":null}]}]""";

    public PartLookupStoreTests()
    {
        Directory.CreateDirectory(root);
        storePath = Path.Combine(root, "serving-store.duckdb");
        using var connection = new DuckDBConnection($"Data Source={storePath}");
        connection.Open();
        Execute(connection, $$"""
            CREATE SCHEMA data;
            CREATE TABLE data.ServingCatalogPart (id VARCHAR, PartNumber VARCHAR, Location VARCHAR, GenuinePartNumber BOOLEAN, PartName VARCHAR,
                DistributorPurchasePrice DECIMAL(18,6), Length DECIMAL(18,6), SupersededTo VARCHAR, SupersededFrom VARCHAR, CountryData VARCHAR, {{Bookkeeping}});
            CREATE TABLE data.ServingStockPart (id VARCHAR, PartNumber VARCHAR, Location VARCHAR, GenuinePartNumber BOOLEAN, AvailableQuantity DECIMAL(18,6), {{Bookkeeping}});
            INSERT INTO data.ServingCatalogPart VALUES
                ('P1', 'P1', '', true, 'OIL FILTER', 40.428571, 12.500000, '[{"PartNumber":"P1N","SupersessionCode":1}]', '[]', '{{P1CountryData}}', false, 10),
                ('P2', 'P2', '', true, 'GONE', 1, NULL, '[]', '[]', '[]', true, 11),
                ('p4', 'p4', '', false, 'STORED LOWER CASE', 1, NULL, '[]', '[]', '[]', false, 12);
            INSERT INTO data.ServingStockPart VALUES
                ('P1', 'P1', 'UZ-UZ-FZS', true, 3.000000, false, 20),
                ('P1', 'P1', 'UZ-UZ-BS', true, 7.000000, false, 21),
                ('P1', 'P1', 'UZ-UZ-OLD', true, 1, true, 22),
                ('P3', 'P3', 'UZ-UZ-BS', true, 2, false, 23);
            """);
    }

    public void Dispose()
    {
        try { Directory.Delete(root, recursive: true); } catch { /* best effort */ }
    }

    private static void Execute(DuckDBConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static async Task AssertLiveRowsOnly(PartLookupStore store)
    {
        var storage = new DuckDBPartLookupStorageService(store);
        var found = await storage.GetAggregatePartsAsync(["p1", "P2", "P3", "P4", "MISSING", " ", "p1"]);

        // Matched upper-cased, as the Cosmos query matches; a tombstoned part and an unknown one are not found,
        // and a row stored lower-case is not found either (Cosmos would not find it).
        Assert.Equal(["P3", "p1"], found.Keys.Order(StringComparer.Ordinal));

        var p1 = found["p1"];
        var catalog = Assert.Single(p1.CatalogParts);
        Assert.Equal("OIL FILTER", catalog.PartName);
        Assert.Equal("40.428571", catalog.DistributorPurchasePrice!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal("12.5", catalog.Length!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));   // no DECIMAL(18,6) scale
        Assert.Equal("P1N", Assert.Single(catalog.SupersededTo).PartNumber);
        Assert.Empty(catalog.SupersededFrom);
        var uz = catalog.CountryData.First();
        Assert.Equal(3, uz.CountryID);
        Assert.Equal(673392.857142857m, Assert.Single(uz.RegionPrices).RetailPrice);   // JSON keeps every digit
        Assert.Equal(450000.5m, uz.RegionPrices.Single().WarrantyPrice);

        // Stock in part and location order; the tombstoned location is gone.
        Assert.Equal(["UZ-UZ-BS", "UZ-UZ-FZS"], p1.StockParts.Select(x => x.Location));
        Assert.Equal("7", p1.StockParts.First().AvailableQuantity!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Empty(p1.CompanyDeadStockParts);                                   // dead stock is off by default

        // A part with stock and no catalog is found, as in Cosmos, with no catalog.
        Assert.Empty(found["P3"].CatalogParts);
        Assert.Equal(2m, Assert.Single(found["P3"].StockParts).AvailableQuantity);

        Assert.Null(await storage.GetAggregatePartAsync("P2"));
        Assert.NotNull(await storage.GetAggregatePartAsync("P1"));
    }

    [Fact]
    public async Task HawtaStore_ReadsLiveRowsOnly_ByTheUpperCasedPartNumber()
    {
        var store = PartLookupStore.HawtaStore(storePath);
        Assert.Equal("data.\"ServingCatalogPart\"", store.CatalogParts);
        Assert.Null(store.DeadStockParts);
        await AssertLiveRowsOnly(store);
    }

    [Fact]
    public async Task HawtaPublish_ReadsTheSamePartsFromTheManifestParquet()
    {
        var store = PartLookupStore.HawtaPublish(Publish("company-data-read"));
        Assert.StartsWith("read_parquet([", store.CatalogParts);
        Assert.StartsWith("read_parquet([", store.StockParts);
        await AssertLiveRowsOnly(store);
    }

    [Fact]
    public async Task HawtaStore_APartTableTheStoreLacks_FailsAtTheFirstRead_NamingIt()
    {
        var store = PartLookupStore.HawtaStore(storePath, tables: new PartTables { CompanyDeadStockPart = "CompanyDeadStockPart" });
        var exception = await Assert.ThrowsAnyAsync<Exception>(() => new DuckDBPartLookupStorageService(store).GetAggregatePartsAsync(["P1"]));
        Assert.Contains("ServingCompanyDeadStockPart", exception.Message);
    }

    [Fact]
    public void HawtaPublish_APartTableTheSetLacks_FailsWhenBound_NamingIt()
    {
        var manifestPath = Publish("company-data-read");
        var exception = Assert.Throws<InvalidOperationException>(() =>
            PartLookupStore.HawtaPublish(manifestPath, tables: new PartTables { CompanyDeadStockPart = "CompanyDeadStockPart" }));
        Assert.Contains("ServingCompanyDeadStockPart", exception.Message);
        Assert.Contains("ServingCatalogPart", exception.Message);   // the manifest's own list
    }

    [Fact]
    public async Task ReadSnapshot_ReadsTheCanonicalTables_WithNoLiveRowPredicate()
    {
        var snapshotPath = Path.Combine(root, "read-snapshot.duckdb");
        using (var connection = new DuckDBConnection($"Data Source={snapshotPath}"))
        {
            connection.Open();
            Execute(connection, """
                CREATE TABLE CatalogPart (id VARCHAR, PartNumber VARCHAR, PartName VARCHAR, CountryData VARCHAR);
                CREATE TABLE StockPart (id VARCHAR, PartNumber VARCHAR, Location VARCHAR, AvailableQuantity DECIMAL(18,6));
                INSERT INTO CatalogPart VALUES ('P9', 'P9', 'BOLT', NULL);
                """);
        }

        var store = PartLookupStore.ReadSnapshot(snapshotPath);
        Assert.Null(store.LiveRows);
        var part = await new DuckDBPartLookupStorageService(store).GetAggregatePartAsync("p9");
        Assert.Equal("BOLT", Assert.Single(part.CatalogParts).PartName);
        Assert.Empty(part.CatalogParts.Single().CountryData);   // a NULL JSON cell reads as no country data, never null
        Assert.Empty(part.StockParts);
    }

    [Fact]
    public async Task CatalogPartShouldComeFromStock_TakesTheCatalogFromTheStockRows_AsTheCosmosStorageDoes()
    {
        var storage = new DuckDBPartLookupStorageService(PartLookupStore.HawtaStore(storePath),
            new LookupOptions { CatalogPartShouldComeFromStock = true });
        var p1 = await storage.GetAggregatePartAsync("P1");
        Assert.Equal(2, p1.CatalogParts.Count());                    // one per stock row, as Cosmos builds it
        Assert.All(p1.CatalogParts, Assert.Null);                    // these stock rows carry no catalog
    }

    [Fact]
    public async Task LookupManyAsync_OneStorageRead_EvaluatesEachPart_KeyedAsPassed()
    {
        var options = new LookupOptions
        {
            // A host's price resolver sees what it sees on the single lookup, unchanged.
            PartLookupPriceResolver = resolver => ValueTask.FromResult((resolver.Value!.DistributorPurchasePrice, resolver.Value.Prices)),
        };
        var storage = new DuckDBPartLookupStorageService(PartLookupStore.HawtaStore(storePath), options);
        var service = new PartLookupService(partLookupCosmosService: null!, storage, services: null!, logCosmosService: null!, options);

        var parts = await service.LookupManyAsync(["P-1", "P2", "P3"]);

        Assert.Equal(["P-1", "P3"], parts.Keys.Order(StringComparer.Ordinal));
        var p1 = parts["P-1"];
        Assert.Equal("P1", p1.PartNumber);                            // typed with a hyphen, stored without
        Assert.Equal("OIL FILTER", p1.PartDescription);
        Assert.Equal(40.428571m, p1.DistributorPurchasePrice);
        var uz = p1.Prices.Single(x => x.CountryID == "3");
        Assert.Equal(450000.5m, uz.WarrantyPrice.Value);
        Assert.Equal(["UZ-UZ-BS", "UZ-UZ-FZS"], p1.StockParts.Select(x => x.LocationID));

        var single = await service.LookupAsync("P-1", skipLogging: true);
        Assert.Equal(JsonSerializer.Serialize(single), JsonSerializer.Serialize(p1));   // the batch builds exactly what the single lookup builds
    }

    [Theory]
    [InlineData("ZT5148-L40RCF", "ZT5148-L40RCF", "CAMERA")]      // stored with its hyphen
    [InlineData("zt5148-l40rcf", "zt5148-l40rcf", "CAMERA")]
    [InlineData("43512-60280", "4351260280", "DISC")]             // typed with one, stored without
    [InlineData("4351260280", "4351260280", "DISC")]
    [InlineData("AB-1", "AB1", "WITHOUT")]                        // both are stored: the one without hyphens wins, as always
    [InlineData("AB1", "AB1", "WITHOUT")]
    [InlineData("ZT5148L40RCF", null, null)]                      // stored with a hyphen, typed without: not found
    [InlineData("90915-10009", "9091510009", "FILTER")]           // stock stored with a hyphen does not hide the catalog stored without
    [InlineData("STOCK-ONLY", null, null)]                        // a hyphenated stock row alone is not an answer
    [InlineData("NO-PART", null, null)]
    public async Task Hyphens_WithoutThemFirst_ThenTheNumberAsTyped(string typed, string? foundNumber, string? description)
    {
        using (var connection = new DuckDBConnection($"Data Source={storePath}"))
        {
            connection.Open();
            Execute(connection, """
                INSERT INTO data.ServingCatalogPart VALUES
                    ('1', 'ZT5148-L40RCF', '', true, 'CAMERA', 1, NULL, '[]', '[]', '[]', false, 30),
                    ('2', '4351260280', '', true, 'DISC', 1, NULL, '[]', '[]', '[]', false, 31),
                    ('3', 'AB-1', '', true, 'WITH', 1, NULL, '[]', '[]', '[]', false, 32),
                    ('4', 'AB1', '', true, 'WITHOUT', 1, NULL, '[]', '[]', '[]', false, 33),
                    ('5', '9091510009', '', true, 'FILTER', 1, NULL, '[]', '[]', '[]', false, 34);
                INSERT INTO data.ServingStockPart VALUES
                    ('6', '90915-10009', 'DEALER', true, 4, false, 35),
                    ('7', 'STOCK-ONLY', 'DEALER', true, 4, false, 36);
                """);
        }

        var options = new LookupOptions();
        var storage = new DuckDBPartLookupStorageService(PartLookupStore.HawtaStore(storePath), options);
        var service = new PartLookupService(partLookupCosmosService: null!, storage, services: null!, logCosmosService: null!, options);

        var single = await service.LookupAsync(typed, skipLogging: true);
        Assert.Equal(foundNumber, single?.PartNumber);
        Assert.Equal(description, single?.PartDescription);

        var many = await service.LookupManyAsync([typed]);
        Assert.Equal(JsonSerializer.Serialize(single), JsonSerializer.Serialize(many.GetValueOrDefault(typed)));
    }

    [Fact]
    public async Task Hyphens_CatalogFromStock_ThePartStoredWithItsHyphenIsFound()
    {
        // A host whose catalog comes from its stock rows (CatalogPartShouldComeFromStock).
        var service = new PartLookupService(null!, new CatalogFromStockStorage("ZT5148-L40RCF", "CAMERA"), null!, null!, new LookupOptions());

        var part = await service.LookupAsync("ZT5148-L40RCF", skipLogging: true);
        Assert.Equal("ZT5148-L40RCF", part.PartNumber);
        Assert.Equal("CAMERA", part.PartDescription);
        Assert.Null(await service.LookupAsync("ZT5148L40RCF", skipLogging: true));
    }

    private sealed class CatalogFromStockStorage(string number, string name) : IPartLookupStorageService
    {
        public Task<PartAggregateCosmosModel> GetAggregatePartAsync(string partNumber)
        {
            if (partNumber != number)
                return Task.FromResult<PartAggregateCosmosModel>(null!);

            var catalog = new ShiftSoftware.ADP.Models.Part.CatalogPartModel { PartNumber = number, PartName = name };
            return Task.FromResult(new PartAggregateCosmosModel
            {
                CatalogParts = [catalog],
                StockParts = [new() { PartNumber = number, Location = "A", CatalogPart = catalog }],
                CompanyDeadStockParts = [],
            });
        }

        public Task<IReadOnlyDictionary<string, PartAggregateCosmosModel>> GetAggregatePartsAsync(IEnumerable<string> partNumbers) =>
            throw new NotSupportedException();
    }

    private string Publish(string snapshotName)
    {
        var directory = Path.Combine(root, "publish");
        Directory.CreateDirectory(directory);
        const string stamp = "20261203120000000";
        var tables = new List<PublishedTableManifest>();
        using (var connection = new DuckDBConnection($"Data Source={storePath};ACCESS_MODE=READ_ONLY"))
        {
            connection.Open();
            foreach (var table in new[] { "ServingCatalogPart", "ServingStockPart" })
            {
                Directory.CreateDirectory(Path.Combine(directory, table));
                var file = Path.Combine(directory, table, stamp + ".parquet").Replace('\\', '/');
                Execute(connection, $"COPY (SELECT * FROM data.\"{table}\" ORDER BY rowid) TO '{file}' (FORMAT parquet)");
                tables.Add(new PublishedTableManifest(table, PublishedTableLocation.Parquet($"{table}/{stamp}.parquet"), stamp, 0, "0", null, DateTime.UtcNow)
                {
                    SourceCatalog = [new PublishedSourceCatalogEntry("serving-" + table.ToLowerInvariant(), null, SourceRecordIdentityDescriptor.LogicalKey("id"))],
                });
            }
        }

        var manifest = new PublishedSnapshot(
            PublishedSnapshot.CurrentManifestVersion, snapshotName, stamp, DateTime.UtcNow, 5, "test", ".", "latest-per-table", tables)
        {
            ChangeSequenceHighWatermark = 23,
        };
        var manifestPath = Path.Combine(directory, $"{snapshotName}-{stamp}.json");
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest, new JsonSerializerOptions { Converters = { new JsonStringEnumConverter() } }));
        return manifestPath;
    }
}
