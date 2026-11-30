using DuckDB.NET.Data;
using Moq;
using Newtonsoft.Json;
using ShiftSoftware.ADP.Lookup.Services;
using ShiftSoftware.ADP.Lookup.Services.Aggregate;
using ShiftSoftware.ADP.Lookup.Services.DTOsAndModels.VehicleLookup;
using ShiftSoftware.ADP.Lookup.Services.DuckDB.Reports;
using ShiftSoftware.ADP.Lookup.Services.DuckDB.Streaming;
using ShiftSoftware.ADP.Lookup.Services.Services;
using ShiftSoftware.ADP.Models.Vehicle;

namespace Lookup.Services.Tests;

public class VehicleManufacturerRecordTests
{
    private const string Vin = "SYNTHETICVEHICLE1";
    private static readonly DateTime Read = new(2026, 11, 19);

    private static ManufacturerVehicleRecordModel Record() => new()
    {
        id = Vin,
        VIN = Vin,
        Katashiki = "ABC100L-XYZ",
        CatalogCode = "000001",
        ModelDescription = "SAMPLE FAMILY",
        ProductionDate = new DateTime(2024, 5, 1),
        EngineCode = "ENG1",
        TransmissionCode = "TRN1",
        ExteriorColorCode = "218",
        InteriorColorCode = "20",
        InteriorTrimCode = "LA20",
        Options = new() { ["GRADE"] = "HIGH", ["SPARE TYRE"] = "" },
        Source = "Sample catalogue",
        RecordedAt = Read,
    };

    private static CompanyDataAggregateModel Aggregate(bool authorized, bool withRecord, string color = "1G3", string trim = "10", DateTime? production = null)
    {
        var aggregate = new CompanyDataAggregateModel { VIN = Vin };
        if (authorized)
            aggregate.VehicleEntries.Add(new()
            {
                VIN = Vin, BrandID = 1, VariantCode = "ABC100LXYZ01202400", Katashiki = "ABC100L-OWN",
                ExteriorColorCode = color, InteriorColorCode = trim, ProductionDate = production,
            });
        if (withRecord)
            aggregate.ManufacturerRecords.Add(Record());
        return aggregate;
    }

    private static Mock<IVehicleLookupStorageService> Storage(CompanyDataAggregateModel aggregate)
    {
        var storage = new Mock<IVehicleLookupStorageService>();
        storage.Setup(s => s.GetAggregatedCompanyData(Vin)).ReturnsAsync(aggregate);
        storage.Setup(s => s.GetServiceItemsAsync(It.IsAny<bool>())).ReturnsAsync(new List<ServiceItemModel>());
        storage.Setup(s => s.GetVehicleModelsAsync(It.IsAny<string>(), It.IsAny<long?>()))
            .ReturnsAsync(new VehicleModelModel { Engine = "V6", Transmission = "10AT" });
        storage.Setup(s => s.GetExteriorColorsAsync("218", It.IsAny<long?>())).ReturnsAsync(new ColorModel { Code = "218", Description = "Black" });
        storage.Setup(s => s.GetExteriorColorsAsync("1G3", It.IsAny<long?>())).ReturnsAsync(new ColorModel { Code = "1G3", Description = "Grey" });
        storage.Setup(s => s.GetInteriorColorsAsync("20", It.IsAny<long?>())).ReturnsAsync(new ColorModel { Code = "20", Description = "Dark" });
        storage.Setup(s => s.GetInteriorColorsAsync("10", It.IsAny<long?>())).ReturnsAsync(new ColorModel { Code = "10", Description = "Light" });
        return storage;
    }

    private static LookupOptions Options(ManufacturerRecordFieldSource source) => new()
    {
        ManufacturerRecord = new()
        {
            ExteriorColor = source, InteriorColor = source, ProductionDate = source, PowertrainCodes = source,
            PlaceholderColorCodes = ["UNKNOWN"],
        },
    };

    private static readonly VehicleLookupRequestOptions Ask = new() { IncludeManufacturerRecord = true };

    /// <summary>Everything the lookup answered, without the record's own field.</summary>
    private static string Rest(VehicleLookupDTO lookup)
    {
        lookup.ManufacturerRecord = null;
        return JsonConvert.SerializeObject(lookup);
    }

    [Theory]
    [InlineData(ManufacturerRecordFieldSource.Distributor)]
    [InlineData(ManufacturerRecordFieldSource.FillFromManufacturer)]
    [InlineData(ManufacturerRecordFieldSource.Manufacturer)]
    public async Task A_vin_with_only_a_manufacturer_record_stays_unauthorized_and_gets_no_identity(ManufacturerRecordFieldSource source)
    {
        var options = Options(source);
        var with = Aggregate(authorized: false, withRecord: true);
        var without = Aggregate(authorized: false, withRecord: false);

        var online = await new VehicleLookupService(Storage(with).Object, options: options).LookupAsync(Vin, Ask);
        var bulk = await new VehicleLookupService(Storage(with).Object, options: options).LookupAsync(with, Ask);
        var bare = await new VehicleLookupService(Storage(without).Object, options: options).LookupAsync(Vin, Ask);

        foreach (var lookup in new[] { online, bulk })
        {
            Assert.False(lookup.IsAuthorized);
            Assert.Equal("ABC100L-XYZ", lookup.ManufacturerRecord.Katashiki);
            Assert.Equal("Black", lookup.ManufacturerRecord.ExteriorColor.Description);
            Assert.Empty(lookup.ManufacturerRecord.UsedFor);
            Assert.Null(lookup.Identifiers.Katashiki);
            Assert.Null(lookup.Identifiers.Color);
            Assert.Null(lookup.BasicModelCode);
            Assert.Null(lookup.VehicleSpecification.ProductionDate);
            Assert.Null(lookup.VehicleSpecification.EngineCode);
        }

        // Warranty, service items, campaigns and the rest are what they are for a VIN with no record at all.
        Assert.Null(bare.ManufacturerRecord);
        var expected = Rest(bare);
        Assert.Equal(expected, Rest(online));
        Assert.Equal(expected, Rest(bulk));
    }

    [Fact]
    public async Task By_default_a_record_changes_nothing_on_an_authorized_vehicle()
    {
        var with = Aggregate(authorized: true, withRecord: true);
        var without = Aggregate(authorized: true, withRecord: false);

        var online = await new VehicleLookupService(Storage(with).Object, options: new LookupOptions()).LookupAsync(Vin, Ask);
        var bulk = await new VehicleLookupService(Storage(with).Object, options: new LookupOptions()).LookupAsync(with, Ask);
        var bare = await new VehicleLookupService(Storage(without).Object, options: new LookupOptions()).LookupAsync(Vin, Ask);

        Assert.True(online.IsAuthorized);
        Assert.Empty(online.ManufacturerRecord.UsedFor);
        Assert.Equal(["GRADE", "SPARE TYRE"], online.ManufacturerRecord.Options.Select(x => x.Name));
        Assert.Equal(string.Empty, online.ManufacturerRecord.Options[1].Value);

        var expected = Rest(bare);
        Assert.Equal(expected, Rest(online));
        Assert.Equal(expected, Rest(bulk));
    }

    [Fact]
    public async Task Without_the_request_switch_no_record_is_returned()
    {
        var aggregate = Aggregate(authorized: true, withRecord: true);

        var result = await new VehicleLookupService(Storage(aggregate).Object, options: new LookupOptions()).LookupAsync(Vin, new VehicleLookupRequestOptions());

        Assert.Null(result.ManufacturerRecord);
    }

    [Theory]
    [InlineData("UNKNOWN", "218", "Black", true)]   // the host's placeholder
    [InlineData("unknown", "218", "Black", true)]
    [InlineData(null, "218", "Black", true)]        // nothing recorded
    [InlineData("1G3", "1G3", "Grey", false)]       // a colour the distributor names stays
    public async Task Fill_takes_a_colour_the_distributor_does_not_know(string distributorColor, string expectedCode, string expectedDescription, bool filled)
    {
        var aggregate = Aggregate(authorized: true, withRecord: true, color: distributorColor);

        var online = await new VehicleLookupService(Storage(aggregate).Object, options: Options(ManufacturerRecordFieldSource.FillFromManufacturer)).LookupAsync(Vin, Ask);
        var bulk = await new VehicleLookupService(Storage(aggregate).Object, options: Options(ManufacturerRecordFieldSource.FillFromManufacturer)).LookupAsync(aggregate, Ask);

        foreach (var lookup in new[] { online, bulk })
        {
            Assert.Equal(expectedCode, lookup.Identifiers.Color);
            Assert.Equal(expectedDescription, lookup.VehicleSpecification.ExteriorColor);
            Assert.Equal(filled, lookup.ManufacturerRecord.UsedFor.Contains(VehicleManufacturerRecordEvaluatorFields.ExteriorColor));
            // The interior colour the distributor names is kept.
            Assert.Equal("10", lookup.Identifiers.Trim);
            Assert.DoesNotContain(VehicleManufacturerRecordEvaluatorFields.InteriorColor, lookup.ManufacturerRecord.UsedFor);
            // Identity is never taken from the record.
            Assert.Equal("ABC100L-OWN", lookup.Identifiers.Katashiki);
            Assert.Equal("ABC100", lookup.BasicModelCode);
        }

        // The distributor's own record is not changed.
        Assert.Equal(distributorColor, aggregate.VehicleEntries.Single().ExteriorColorCode);
    }

    [Fact]
    public async Task Fill_applies_whether_or_not_the_request_asks_for_the_record()
    {
        var aggregate = Aggregate(authorized: true, withRecord: true, color: "UNKNOWN");

        var result = await new VehicleLookupService(Storage(aggregate).Object, options: Options(ManufacturerRecordFieldSource.FillFromManufacturer))
            .LookupAsync(Vin, new VehicleLookupRequestOptions());

        Assert.Null(result.ManufacturerRecord);
        Assert.Equal("218", result.Identifiers.Color);
        Assert.Equal("Black", result.VehicleSpecification.ExteriorColor);
    }

    [Fact]
    public async Task A_request_can_say_which_source_wins_in_place_of_the_hosts_options()
    {
        var aggregate = Aggregate(authorized: true, withRecord: true, color: "UNKNOWN");
        var fill = Options(ManufacturerRecordFieldSource.FillFromManufacturer).ManufacturerRecord;

        // The host fills nothing. One request asks for the fill: it alone sees the manufacturer's colour.
        var quietHost = new LookupOptions();
        foreach (var bulk in new[] { false, true })
        {
            var asked = new VehicleLookupRequestOptions { IncludeManufacturerRecord = true, ManufacturerRecord = fill };
            var service = new VehicleLookupService(Storage(aggregate).Object, options: quietHost);

            var withTheChoice = bulk ? await service.LookupAsync(aggregate, asked) : await service.LookupAsync(Vin, asked);
            var everyoneElse = bulk ? await service.LookupAsync(aggregate, new VehicleLookupRequestOptions()) : await service.LookupAsync(Vin, new VehicleLookupRequestOptions());

            Assert.Equal("218", withTheChoice.Identifiers.Color);
            Assert.Contains(VehicleManufacturerRecordEvaluatorFields.ExteriorColor, withTheChoice.ManufacturerRecord.UsedFor);
            Assert.Equal("UNKNOWN", everyoneElse.Identifiers.Color);
            Assert.Null(everyoneElse.ManufacturerRecord);
        }

        // The other way round: the host fills, and one request asks for the distributor's values untouched.
        var fillingHost = Options(ManufacturerRecordFieldSource.FillFromManufacturer);
        var untouched = await new VehicleLookupService(Storage(aggregate).Object, options: fillingHost)
            .LookupAsync(Vin, new VehicleLookupRequestOptions { ManufacturerRecord = new ManufacturerRecordOptions() });
        Assert.Equal("UNKNOWN", untouched.Identifiers.Color);
    }

    [Fact]
    public async Task Fill_keeps_a_production_date_the_distributor_has_and_fills_an_empty_one()
    {
        var own = new DateTime(2024, 4, 1);
        var has = Aggregate(authorized: true, withRecord: true, production: own);
        var hasNone = Aggregate(authorized: true, withRecord: true);
        var options = Options(ManufacturerRecordFieldSource.FillFromManufacturer);

        var kept = await new VehicleLookupService(Storage(has).Object, options: options).LookupAsync(Vin, Ask);
        var filled = await new VehicleLookupService(Storage(hasNone).Object, options: options).LookupAsync(Vin, Ask);

        Assert.Equal(own, kept.VehicleSpecification.ProductionDate);
        Assert.DoesNotContain(VehicleManufacturerRecordEvaluatorFields.ProductionDate, kept.ManufacturerRecord.UsedFor);
        Assert.Equal(new DateTime(2024, 5, 1), filled.VehicleSpecification.ProductionDate);
        Assert.Contains(VehicleManufacturerRecordEvaluatorFields.ProductionDate, filled.ManufacturerRecord.UsedFor);
    }

    [Fact]
    public async Task Manufacturer_overrules_what_the_distributor_names_and_the_codes_get_members_of_their_own()
    {
        var aggregate = Aggregate(authorized: true, withRecord: true, production: new DateTime(2024, 4, 1));

        var result = await new VehicleLookupService(Storage(aggregate).Object, options: Options(ManufacturerRecordFieldSource.Manufacturer)).LookupAsync(Vin, Ask);

        Assert.Equal("218", result.Identifiers.Color);
        Assert.Equal("20", result.Identifiers.Trim);
        Assert.Equal("Dark", result.VehicleSpecification.InteriorColor);
        Assert.Equal(new DateTime(2024, 5, 1), result.VehicleSpecification.ProductionDate);
        // The catalogue's descriptions stay; the vehicle's own codes stand beside them.
        Assert.Equal("V6", result.VehicleSpecification.Engine);
        Assert.Equal("ENG1", result.VehicleSpecification.EngineCode);
        Assert.Equal("10AT", result.VehicleSpecification.Transmission);
        Assert.Equal("TRN1", result.VehicleSpecification.TransmissionCode);
        Assert.Equal(
            ["exteriorColor", "interiorColor", "productionDate", "engineCode", "transmissionCode"],
            result.ManufacturerRecord.UsedFor);
        Assert.Equal("ABC100L-OWN", result.Identifiers.Katashiki);
    }

    [Fact]
    public async Task The_newest_record_is_the_one_shown_and_a_deleted_one_is_never_shown()
    {
        var aggregate = Aggregate(authorized: false, withRecord: true);
        var older = Record(); older.RecordedAt = Read.AddDays(-30); older.Katashiki = "OLDER";
        var deleted = Record(); deleted.RecordedAt = Read.AddDays(30); deleted.Katashiki = "DELETED"; deleted.IsDeleted = true;
        aggregate.ManufacturerRecords.InsertRange(0, [older, deleted]);

        var result = await new VehicleLookupService(Storage(aggregate).Object, options: new LookupOptions()).LookupAsync(Vin, Ask);

        Assert.Equal("ABC100L-XYZ", result.ManufacturerRecord.Katashiki);
    }

    [Fact]
    public async Task Both_duckdb_readers_load_the_record_with_its_options_and_a_host_without_the_table_reads_none()
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.duckdb");
        var bare = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.duckdb");
        try
        {
            foreach (var (file, withTable) in new[] { (path, true), (bare, false) })
            {
                using var writer = new DuckDBConnection($"Data Source={file}");
                writer.Open();
                using var command = writer.CreateCommand();
                command.CommandText = """
                    CREATE TABLE VehicleEntry (id VARCHAR, VIN VARCHAR, CompanyID BIGINT, BrandID BIGINT, VariantCode VARCHAR, InvoiceDate TIMESTAMP);
                    INSERT INTO VehicleEntry VALUES ('e1', 'SYNTHETICVEHICLE1', 5, 1, 'V1', NULL);
                    """ + (withTable ? """
                    CREATE TABLE ManufacturerVehicleRecord (id VARCHAR, VIN VARCHAR, Katashiki VARCHAR, ProductionDate TIMESTAMP,
                        ExteriorColorCode VARCHAR, Options VARCHAR, Source VARCHAR, RecordedAt TIMESTAMP, IsDeleted BOOLEAN);
                    INSERT INTO ManufacturerVehicleRecord VALUES
                        ('SYNTHETICVEHICLE1', 'SYNTHETICVEHICLE1', 'ABC100L-XYZ', TIMESTAMP '2024-05-01 00:00:00', '218',
                            '{"GRADE":"HIGH","SPARE TYRE":""}', 'Sample catalogue', TIMESTAMP '2026-11-19 00:00:00', false),
                        ('gone', 'SYNTHETICVEHICLE1', 'DELETED', NULL, NULL, '{}', 'Sample catalogue', NULL, true);
                    """ : string.Empty);
                command.ExecuteNonQuery();
            }

            var connectionString = $"Data Source={path};ACCESS_MODE=READ_ONLY";
            using var reader = new DuckDBConnection(connectionString);
            reader.Open();
            var perVin = await new DuckDBVehicleLookupStorageService(reader, null!).GetAggregatedCompanyData(Vin);
            using var stream = new VinOrderedAggregateStream(connectionString, [AggregateFamilies.VehicleEntry, AggregateFamilies.ManufacturerVehicleRecord]);
            var streamed = Assert.Single(stream.ToList());

            foreach (var aggregate in new[] { perVin, streamed })
            {
                var record = Assert.Single(aggregate.ManufacturerRecords);
                Assert.Equal("ABC100L-XYZ", record.Katashiki);
                Assert.Equal(new DateTime(2024, 5, 1), record.ProductionDate);
                Assert.Equal("HIGH", record.Options["GRADE"]);
                Assert.Equal(string.Empty, record.Options["SPARE TYRE"]);
            }

            using var bareReader = new DuckDBConnection($"Data Source={bare};ACCESS_MODE=READ_ONLY");
            bareReader.Open();
            Assert.Empty((await new DuckDBVehicleLookupStorageService(bareReader, null!).GetAggregatedCompanyData(Vin)).ManufacturerRecords);
        }
        finally
        {
            File.Delete(path);
            File.Delete(bare);
        }
    }

    [Fact]
    public void Top_level_report_keeps_the_record_in_its_own_columns()
    {
        var row = VehicleReportRows.TopLevel(Vin, new VehicleLookupDTO
        {
            ManufacturerRecord = new()
            {
                Katashiki = "ABC100L-XYZ", ModelDescription = "SAMPLE FAMILY", ProductionDate = new DateTime(2024, 5, 1),
                EngineCode = "ENG1", TransmissionCode = "TRN1", ExteriorColor = new() { Code = "218" }, InteriorColor = new() { Code = "20" },
                Source = "Sample catalogue", UsedFor = ["exteriorColor", "interiorColor"],
            },
        }, null);

        Assert.Equal("ABC100L-XYZ", row.ManufacturerRecordKatashiki);
        Assert.Equal("SAMPLE FAMILY", row.ManufacturerRecordModelDescription);
        Assert.Equal(new DateTime(2024, 5, 1), row.ManufacturerRecordProductionDate);
        Assert.Equal("ENG1", row.ManufacturerRecordEngineCode);
        Assert.Equal("TRN1", row.ManufacturerRecordTransmissionCode);
        Assert.Equal("218", row.ManufacturerRecordExteriorColorCode);
        Assert.Equal("20", row.ManufacturerRecordInteriorColorCode);
        Assert.Equal("Sample catalogue", row.ManufacturerRecordSource);
        Assert.Equal("exteriorColor,interiorColor", row.ManufacturerRecordUsedFor);
        Assert.Equal(string.Empty, row.IdentifiersKatashiki);
    }

    [Fact]
    public void A_report_given_another_request_keeps_its_file_its_rows_and_its_universe()
    {
        var request = new VehicleLookupRequestOptions { IncludeManufacturerRecord = true };

        foreach (var report in new[] { VehicleReports.ServiceItems, VehicleReports.TopLevel, VehicleReports.Ssc })
        {
            var asked = report.With(request);

            Assert.Same(request, asked.Request);
            Assert.Equal(report.Name, asked.Name);
            Assert.Equal(report.RelativePath, asked.RelativePath);
            Assert.Same(report.ServesVehicleWithoutEntry, asked.ServesVehicleWithoutEntry);
            Assert.False(report.Request.IncludeManufacturerRecord);
        }
    }

    /// <summary>The names <see cref="VehicleManufacturerRecordDTO.UsedFor"/> carries.</summary>
    private static class VehicleManufacturerRecordEvaluatorFields
    {
        public const string ExteriorColor = ShiftSoftware.ADP.Lookup.Services.Evaluators.VehicleManufacturerRecordEvaluator.ExteriorColorField;
        public const string InteriorColor = ShiftSoftware.ADP.Lookup.Services.Evaluators.VehicleManufacturerRecordEvaluator.InteriorColorField;
        public const string ProductionDate = ShiftSoftware.ADP.Lookup.Services.Evaluators.VehicleManufacturerRecordEvaluator.ProductionDateField;
    }
}
