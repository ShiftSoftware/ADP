using System.Globalization;
using DuckDB.NET.Data;
using Microsoft.Azure.Cosmos;
using Moq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ShiftSoftware.ADP.Lookup.Services.DuckDB.Streaming;
using ShiftSoftware.ADP.Lookup.Services.Extensions;
using ShiftSoftware.ADP.Lookup.Services.Services;
using ShiftSoftware.ADP.Models;
using ShiftSoftware.ADP.Models.Constants;
using ShiftSoftware.ADP.Models.Service.DuckDB;
using Xunit;

namespace ShiftSoftware.ADP.Lookup.Services.Tests;

/// <summary>
/// Prices and quantities read the same on every runtime: as .NET 10 read them. .NET 11 no longer rounds when it
/// converts a double to a decimal, so run these tests on it too (they target net10.0):
/// <c>DOTNET_ROLL_FORWARD=LatestMajor dotnet test ADP.LookupServices/Lookup.Services.Tests</c>.
/// </summary>
public sealed class ExactDecimalTests : IDisposable
{
    private const string Vin = "VIN00000000000001";

    /// <summary>On these runtimes the runtime's own conversion is the expected answer.</summary>
    private static readonly bool RuntimeRounds = Environment.Version.Major < 11;

    private readonly string databasePath = Path.Combine(Path.GetTempPath(), "exact-decimal-tests", $"{Guid.NewGuid():N}.duckdb");

    public ExactDecimalTests() => Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);

    public void Dispose()
    {
        try { File.Delete(databasePath); } catch { /* best effort */ }
    }

    private static string? Text(decimal? value) => value?.ToString(CultureInfo.InvariantCulture);

    // ---- the conversion ------------------------------------------------------------------------------

    [Theory]
    [InlineData(1.23, "1.23")]
    [InlineData(-1.23, "-1.23")]
    [InlineData(1234567.89, "1234567.89")]
    [InlineData(1.50, "1.5")]
    [InlineData(100d, "100")]
    [InlineData(0d, "0")]
    [InlineData(-0d, "0")]
    [InlineData(10.049999999999999, "10.05")]                       // 17 digits are stored; .NET 10 kept 15
    [InlineData(0.30000000000000004, "0.3")]
    [InlineData(544.6486486486485, "544.648648648648")]             // "G15" gives ...649
    [InlineData(0.9999999999999999, "1.0")]
    [InlineData(100000000000000.5, "100000000000000")]              // a tie goes to the even digit
    [InlineData(100000000000001.5, "100000000000002")]
    [InlineData(1.5E-07, "0.00000015")]
    [InlineData(1E-28, "0.0000000000000000000000000001")]
    [InlineData(1E-30, "0")]
    [InlineData(1E+28, "10000000000000000000000000000")]
    [InlineData(1.2345678901234568E+20, "123456789012346000000")]
    [InlineData(1.23f, "1.23")]
    [InlineData(0.1f, "0.1")]
    [InlineData(16777217.5f, "16777220")]                           // a float keeps 7 digits
    public void ADoubleOrAFloat_IsTheDecimalOfDotNet10(object stored, string expected)
    {
        Assert.Equal(expected, Text(DecimalConversion.ToDecimal(stored)));

        if (RuntimeRounds)
            Assert.Equal(expected, Text(Convert.ToDecimal(stored)));
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(-7.9228162514264338E+28)]
    [InlineData(float.MaxValue)]
    public void ANumberTooLargeForADecimal_StillThrows(object stored) =>
        Assert.Throws<OverflowException>(() => DecimalConversion.ToDecimal(stored));

    [Fact]
    public void AnyOtherValue_IsConvertedByTheRuntime()
    {
        Assert.Equal("10.049999999999999", Text(DecimalConversion.ToDecimal(10.049999999999999m)));
        Assert.Equal("1.50", Text(DecimalConversion.ToDecimal("1.50", CultureInfo.InvariantCulture)));
        Assert.Equal("1.50", Text(DecimalConversion.ToDecimal("1,50", CultureInfo.GetCultureInfo("de-DE"))));
        Assert.Equal("9223372036854775807", Text(DecimalConversion.ToDecimal(long.MaxValue)));
        Assert.Equal("0", Text(DecimalConversion.ToDecimal(null)));
    }

    /// <summary>
    /// One million numbers of every size. The digest was made with the runtime's own conversion on .NET 10, so the
    /// test proves two things: on .NET 10 the helper changes nothing, and on a later runtime it gives the same digits.
    /// </summary>
    [Fact]
    public void AMillionNumbers_HaveTheDigitsOfDotNet10()
    {
        var state = 20260101UL;
        var digest = 0UL;

        for (var i = 0; i < 1_000_000; i++)
        {
            var random = NextRandom(ref state);
            var stored = i % 2 == 0
                ? (random % 100_000_000) / 100d / ((random >> 32) % 5_000 / 100d + 0.01)                                   // a price divided by a rate
                : BitConverter.UInt64BitsToDouble((random & 0x800FFFFFFFFFFFFF) | ((1023 - 97 + (random >> 52) % 193) << 52)); // any double from 2^-97 to 2^96

            var converted = DecimalConversion.ToDecimal(stored);

            if (RuntimeRounds && !decimal.GetBits((decimal)stored).SequenceEqual(decimal.GetBits(converted)))
                Assert.Fail($"{stored:R}: the runtime gives {(decimal)stored}, the helper gives {converted}.");

            foreach (var part in decimal.GetBits(converted))
                digest = digest * 1_000_003 + (uint)part;
        }

        Assert.Equal("073737454FF1328E", digest.ToString("X16"));
    }

    // SplitMix64: the same sequence on every runtime.
    private static ulong NextRandom(ref ulong state)
    {
        var z = state += 0x9E3779B97F4A7C15;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EB;
        return z ^ (z >> 31);
    }

    // ---- a parsed document into its model ------------------------------------------------------------

    private sealed class Sample
    {
        public decimal Price { get; set; }
        public decimal? Discount { get; set; }
        public double? Hours { get; set; }
        public List<decimal> Steps { get; set; } = [];
        public Dictionary<string, decimal?> Times { get; set; } = [];
        public Sample? Child { get; set; }
    }

    /// <summary>A document as the Cosmos client's default serializer gives it, or as a host that reads decimals gives it.</summary>
    private static JObject Parse(string json, bool hostReadsDecimals = false) =>
        JsonConvert.DeserializeObject<JObject>(json, new JsonSerializerSettings
        {
            FloatParseHandling = hostReadsDecimals ? FloatParseHandling.Decimal : FloatParseHandling.Double,
        })!;

    [Theory]
    [InlineData("1.23", "1.23", "1.23")]
    [InlineData("-1.23", "-1.23", "-1.23")]
    [InlineData("1.5E-3", "0.0015", "0.0015")]
    [InlineData("7", "7", "7")]
    [InlineData("-9007199254740993", "-9007199254740993", "-9007199254740993")]                     // more digits than a double holds
    [InlineData("79228162514264337593543950335", "79228162514264337593543950335", "79228162514264337593543950335")]
    [InlineData("\"1.230\"", "1.230", "1.230")]
    [InlineData("10.049999999999999", "10.05", "10.049999999999999")]                               // a decimal from the host stays as it is
    public void ADocument_ReadsItsDecimals_AtEveryDepth(string stored, string expected, string expectedWhenHostReadsDecimals)
    {
        var json = $$"""{"Price":{{stored}},"Discount":{{stored}},"Steps":[{{stored}}],"Times":{"a":{{stored}},"b":null},"Child":{"Price":{{stored}},"Discount":null} }""";

        AssertSample(Parse(json).ToModel<Sample>(), expected);
        AssertSample(Parse(json, hostReadsDecimals: true).ToModel<Sample>(), expectedWhenHostReadsDecimals);

        if (RuntimeRounds)
            AssertSample(Parse(json).ToObject<Sample>()!, expected);

        static void AssertSample(Sample sample, string expected)
        {
            Assert.Equal(expected, Text(sample.Price));
            Assert.Equal(expected, Text(sample.Discount));
            Assert.Equal(expected, Text(Assert.Single(sample.Steps)));
            Assert.Equal(expected, Text(sample.Times["a"]));
            Assert.Null(sample.Times["b"]);
            Assert.Equal(expected, Text(sample.Child!.Price));
            Assert.Null(sample.Child.Discount);
        }
    }

    [Fact]
    public void ADoubleMember_KeepsEveryDigit() =>
        Assert.Equal(10.049999999999999, Parse("""{"Hours":10.049999999999999}""").ToModel<Sample>().Hours);

    [Theory]
    [InlineData("""{"Child":{"Price":null} }""")]
    [InlineData("""{"Child":{"Price":"not a number"} }""")]
    [InlineData("""{"Child":{"Price":1E+40} }""")]
    [InlineData("""{"Child":{"Price":{} } }""")]
    public void AValueThatIsNotADecimal_FailsAsBefore(string json)
    {
        var before = Record.Exception(() => Parse(json).ToObject<Sample>());
        var now = Record.Exception(() => Parse(json).ToModel<Sample>());

        Assert.NotNull(before);
        Assert.Equal(before.GetType(), now?.GetType());
        Assert.Equal(before.Message, now!.Message);
    }

    // ---- the Cosmos lookups --------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CosmosVehicleLookup_ReadsExactDecimals(bool hostReadsDecimals)
    {
        var documents = new List<dynamic>
        {
            Parse($$"""{"ItemType":"{{ModelTypes.InvoicePartLine}}","ExtendedPrice":1.23,"SoldQuantity":0.1,"OrderQuantity":null}""", hostReadsDecimals),
            Parse($$"""{"ItemType":"{{ModelTypes.InvoiceLaborLine}}","ExtendedPrice":19.99}""", hostReadsDecimals),
            Parse($$"""{"ItemType":"{{ModelTypes.VehicleEntry}}","InvoiceTotal":23456.78}""", hostReadsDecimals),
            Parse($$"""{"ItemType":"{{ModelTypes.ItemClaim}}","Cost":4.35}""", hostReadsDecimals),
            Parse($$"""{"ItemType":"{{ModelTypes.WarrantyClaim}}","LaborLines":[{"Hour":0.7,"DistributorHour":1.1}]}""", hostReadsDecimals),
            Parse($$"""{"ItemType":"{{ModelTypes.SSCAffectedVIN}}","LaborHour1":1.1}""", hostReadsDecimals),
        };

        var aggregate = CosmosVehicleLookupStorageService.ConvertDynamicListItemsToCompanyData(documents);

        var part = Assert.Single(aggregate.PartLines);
        Assert.Equal(1.23m, part.ExtendedPrice);
        Assert.Equal(0.1m, part.SoldQuantity);
        Assert.Null(part.OrderQuantity);
        Assert.Equal(19.99m, Assert.Single(aggregate.LaborLines).ExtendedPrice);
        Assert.Equal(23456.78m, Assert.Single(aggregate.VehicleEntries).InvoiceTotal);
        Assert.Equal(4.35m, Assert.Single(aggregate.ItemClaims).Cost);
        var claimLine = Assert.Single(Assert.Single(aggregate.WarrantyClaims).LaborLines);
        Assert.Equal(0.7m, claimLine.Hour);
        Assert.Equal(1.1m, claimLine.DistributorHour);
        Assert.Equal(1.1d, Assert.Single(aggregate.SSCAffectedVINs).LaborHour1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CosmosPartLookup_ReadsExactDecimals(bool hostReadsDecimals)
    {
        var stock = Parse($$"""{"ItemType":"{{ModelTypes.StockPart}}","AvailableQuantity":2.3,"CatalogPart":{"NetWeight":0.07} }""", hostReadsDecimals);
        var client = CosmosClientReturning<dynamic>(NoSQLConstants.Containers.Parts,
            stock,
            Parse($$"""{"ItemType":"{{ModelTypes.CatalogPart}}","DistributorPurchasePrice":40.43,"CountryData":[{"RegionPrices":[{"RetailPrice":1.23}]}]}""", hostReadsDecimals),
            Parse($$"""{"ItemType":"{{ModelTypes.CompanyDeadStockPart}}","AvailableQuantity":4.35}""", hostReadsDecimals));

        var part = await new PartLookupCosmosService(client, new LookupOptions()).GetAggregatePartAsync("P1");

        var stockPart = Assert.Single(part.StockParts);
        Assert.Equal(2.3m, stockPart.AvailableQuantity);
        Assert.Equal(0.07m, stockPart.CatalogPart.NetWeight);
        var catalogPart = Assert.Single(part.CatalogParts);
        Assert.Equal(40.43m, catalogPart.DistributorPurchasePrice);
        Assert.Equal(1.23m, Assert.Single(Assert.Single(catalogPart.CountryData).RegionPrices).RetailPrice);
        Assert.Equal(4.35m, Assert.Single(part.CompanyDeadStockParts).AvailableQuantity);

        var stockOnly = new PartLookupCosmosService(CosmosClientReturning<dynamic>(NoSQLConstants.Containers.Parts, stock), new LookupOptions());
        Assert.Equal(2.3m, Assert.Single(await stockOnly.GetStockPartsAsync(["P1"])).AvailableQuantity);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CosmosServiceMenu_ReadsExactDecimals(bool hostReadsDecimals)
    {
        var client = CosmosClientReturning<JObject>(NoSQLConstants.Containers.ServiceMenus,
            Parse($$"""{"ItemType":"{{ModelTypes.MenuVariant}}","LabourRate":12.35,"DiscountPercentage":7.1}""", hostReadsDecimals),
            Parse($$"""{"ItemType":"{{ModelTypes.MenuItem}}","Parts":[{"PeriodicQuantity":4.6,"CountryPrices":[{"PartPrice":1.23,"PartFinalPrice":19.99}]}]}""", hostReadsDecimals));

        var documents = await new ServiceMenuCosmosService(client).GetMenuDocumentsAsync("CODE", TestContext.Current.CancellationToken);

        var variant = Assert.Single(documents.Variants);
        Assert.Equal(12.35m, variant.LabourRate);
        Assert.Equal(7.1m, variant.DiscountPercentage);
        var part = Assert.Single(Assert.Single(documents.Items).Parts);
        Assert.Equal(4.6m, part.PeriodicQuantity);
        var price = Assert.Single(part.CountryPrices);
        Assert.Equal(1.23m, price.PartPrice);
        Assert.Equal(19.99m, price.PartFinalPrice);
    }

    private static LookUpCosmosClient CosmosClientReturning<T>(string containerId, params T[] documents)
    {
        var page = new Mock<FeedResponse<T>>();
        page.Setup(x => x.GetEnumerator()).Returns(() => documents.AsEnumerable().GetEnumerator());

        var iterator = new Mock<FeedIterator<T>>();
        iterator.SetupSequence(x => x.HasMoreResults).Returns(true).Returns(false);
        iterator.Setup(x => x.ReadNextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(page.Object);

        var container = new Mock<Container>();
        container.Setup(x => x.GetItemQueryIterator<T>(It.IsAny<QueryDefinition>(), It.IsAny<string>(), It.IsAny<QueryRequestOptions>()))
            .Returns(iterator.Object);

        var client = new Mock<CosmosClient>();
        client.Setup(x => x.GetContainer(It.IsAny<string>(), containerId)).Returns(container.Object);

        return new LookUpCosmosClient(client.Object);
    }

    // ---- the DuckDB lookups: a DOUBLE or a FLOAT column under a decimal member ------------------------

    [Fact]
    public async Task DuckDBVehicleLookup_ReadsExactDecimals_PerVinAndInTheStream()
    {
        Execute($"""
            CREATE TABLE OrderPartLine (id VARCHAR, VIN VARCHAR, ExtendedPrice DOUBLE, SoldQuantity FLOAT, OrderQuantity DOUBLE);
            INSERT INTO OrderPartLine VALUES ('1', '{Vin}', 1.23, 0.1, NULL);
            """);

        using var connection = new DuckDBConnection($"Data Source={databasePath};ACCESS_MODE=READ_ONLY");
        connection.Open();
        var perVin = Assert.Single(await new DuckDBVehicleLookupStorageService(connection, null!)
            .GetAggregatedCompanyData([Vin], [ModelTypes.InvoicePartLine]));

        using var stream = new VinOrderedAggregateStream($"Data Source={databasePath};ACCESS_MODE=READ_ONLY",
            [AggregateFamilies.OrderPartLine], requireVehicleEntry: false);
        var streamed = Assert.Single(stream.ToList());

        foreach (var line in new[] { Assert.Single(perVin.PartLines), Assert.Single(streamed.PartLines) })
        {
            Assert.Equal(1.23m, line.ExtendedPrice);
            Assert.Equal(0.1m, line.SoldQuantity);
            Assert.Null(line.OrderQuantity);
        }
    }

    [Fact]
    public async Task DuckDBServiceMenu_ReadsExactDecimals()
    {
        // Every table gets every column the test needs; the reader takes the ones its model has.
        var tables = typeof(ServiceMenuDuckDBTables).GetFields().Select(field => (string)field.GetValue(null)!).Distinct();
        Execute(string.Concat(tables.Select(table =>
            $"CREATE TABLE {table} (ID BIGINT, MenuID BIGINT, BasicModelCode VARCHAR, MenuVariantID BIGINT, MenuItemID BIGINT, MenuItemPartID BIGINT, LabourRate DOUBLE, PartPrice DOUBLE, PartFinalPrice FLOAT);")) +
            $"""
            INSERT INTO {ServiceMenuDuckDBTables.Menu} (ID, BasicModelCode) VALUES (1, 'CODE');
            INSERT INTO {ServiceMenuDuckDBTables.MenuVariant} (ID, MenuID, LabourRate) VALUES (2, 1, 12.35);
            INSERT INTO {ServiceMenuDuckDBTables.MenuItem} (ID, MenuVariantID) VALUES (3, 2);
            INSERT INTO {ServiceMenuDuckDBTables.MenuItemPart} (ID, MenuItemID) VALUES (4, 3);
            INSERT INTO {ServiceMenuDuckDBTables.MenuItemPartCountryPrice} (ID, MenuItemPartID, PartPrice, PartFinalPrice) VALUES (5, 4, 1.23, 19.99);
            """);

        using var storage = new DuckDBServiceMenuLookupStorageService($"Data Source={databasePath};ACCESS_MODE=READ_ONLY");
        var documents = await storage.GetMenuDocumentsAsync("CODE", TestContext.Current.CancellationToken);

        Assert.Equal(12.35m, Assert.Single(documents.Variants).LabourRate);
        var price = Assert.Single(Assert.Single(Assert.Single(documents.Items).Parts).CountryPrices);
        Assert.Equal(1.23m, price.PartPrice);
        Assert.Equal(19.99m, price.PartFinalPrice);
    }

    private void Execute(string sql)
    {
        using var connection = new DuckDBConnection($"Data Source={databasePath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
