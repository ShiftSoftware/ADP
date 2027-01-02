using Microsoft.Extensions.Configuration;
using Xunit;

namespace ShiftSoftware.ADP.Hawta.Hosting.Tests;

public sealed class SettingsReaderTests
{
    private const string Emulator = "UseDevelopmentStorage=true";
    private const string Sas = "BlobEndpoint=https://account.made-up.invalid;SharedAccessSignature=sv=2023-01-03&sig=SECRETVALUE%3D";

    private static readonly string Folder = Path.Combine(Path.GetTempPath(), "hawta");

    private static IConfigurationSection Agent(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.ToDictionary(value => "Agent:" + value.Key, value => value.Value))
            .Build().GetSection("Agent");

    private static Func<string, string?> Env(params (string Key, string Value)[] values) =>
        key => values.FirstOrDefault(value => value.Key == key).Value;

    private static string Refusal(Action read) => Assert.Throws<InvalidOperationException>(read).Message;

    // ---- The publish place

    [Fact]
    public void ThePublishPlace_IsTheContainer_ThenTheFolder_ThenTheDefault()
    {
        var blob = HawtaSettingsReader.ReadPublishStore(
            Agent(("PublishConnectionString", Emulator), ("PublishContainer", "sets"), ("PublishPrefix", "a/b"), ("PublishDirectory", Folder)),
            null, out var place);
        Assert.Equal(("az://sets/a/b", "az://sets/a/b"), (Assert.IsType<BlobPublishStore>(blob).Root, place));

        Assert.IsType<LocalPublishStore>(HawtaSettingsReader.ReadPublishStore(Agent(("PublishDirectory", Folder)), "default", out place));
        Assert.Equal(Folder, place);

        HawtaSettingsReader.ReadPublishStore(Agent(), Folder, out place);
        Assert.Equal(Folder, place);
    }

    [Fact]
    public void ThePublishPlace_IsNeverGuessed_AndNeverShowsTheCredential()
    {
        Assert.Contains("PublishContainer", Refusal(() =>
            HawtaSettingsReader.ReadPublishStore(Agent(("PublishConnectionString", Emulator)), Folder, out _)));
        Assert.Contains("names no place to publish to", Refusal(() => HawtaSettingsReader.ReadPublishStore(Agent(), null, out _)));

        HawtaSettingsReader.ReadPublishStore(Agent(("PublishConnectionString", Sas), ("PublishContainer", "sets")), null, out var place);
        Assert.Equal("az://sets", place);
    }

    // ---- The write gate

    [Fact]
    public void TheGate_KeepsTheEnginesOwnLimit_UnlessTheSettingIsGiven()
    {
        var gate = HawtaSettingsReader.ReadWriteGate(Agent(("GateConnectionString", Emulator)), "set")!;

        Assert.Equal("set", gate.GateName);
        Assert.Equal(new SnapshotWriteGateOptions { ConnectionString = "x", GateName = "x" }.MaxSelfRecoveriesInARow, gate.MaxSelfRecoveriesInARow);
        Assert.Null(HawtaSettingsReader.ReadWriteGate(Agent(), "set"));

        int Limit(string value) => HawtaSettingsReader.ReadWriteGate(
            Agent(("GateConnectionString", Emulator), ("GateMaxSelfRecoveriesInARow", value)), "set")!.MaxSelfRecoveriesInARow;
        Assert.Equal(0, Limit("0"));
        Assert.Equal(5, Limit("5"));
        Assert.Contains("GateMaxSelfRecoveriesInARow", Refusal(() => Limit("-1")));
    }

    [Fact]
    public void OnlyTheLoop_TakesTheGateOver_AfterTheWaitThatIsSet()
    {
        SnapshotWriteGateOptions Gate(bool loop, params (string, string?)[] values) =>
            HawtaSettingsReader.ReadWriteGate(Agent([("GateConnectionString", Emulator), .. values]), "set", loop)!;

        Assert.Equal((TimeSpan.FromMinutes(5), 5), (Gate(true).TakeOverAfter, Gate(true).MaxSilentEndsIn24Hours));
        Assert.Null(Gate(false).TakeOverAfter);
        Assert.Null(Gate(true, ("GateTakeOverAfterMinutes", "0")).TakeOverAfter);
        var set = Gate(true, ("GateTakeOverAfterMinutes", "12"), ("GateMaxSilentEndsIn24Hours", "3"));
        Assert.Equal((TimeSpan.FromMinutes(12), 3), (set.TakeOverAfter, set.MaxSilentEndsIn24Hours));

        Assert.Contains("GateTakeOverAfterMinutes", Refusal(() => Gate(true, ("GateTakeOverAfterMinutes", "4"))));
        Assert.Contains("GateTakeOverAfterMinutes", Refusal(() => Gate(true, ("GateTakeOverAfterMinutes", "-1"))));
        Assert.Contains("GateMaxSilentEndsIn24Hours", Refusal(() => Gate(true, ("GateMaxSilentEndsIn24Hours", "0"))));
    }

    [Fact]
    public void TheLoopKeepsTheGate_OnlyWhenItIsOn_AndMayTakeOver()
    {
        bool Keeps(params (string, string?)[] values) =>
            HawtaSettingsReader.LoopKeepsGate(Agent([("Enabled", "true"), ("GateConnectionString", Emulator), .. values]), "set");

        Assert.True(Keeps(("KeepGate", "true")));
        Assert.False(Keeps());
        Assert.False(Keeps(("KeepGate", "true"), ("GateTakeOverAfterMinutes", "0")));
        Assert.False(HawtaSettingsReader.LoopKeepsGate(Agent(("Enabled", "false"), ("KeepGate", "true"), ("GateConnectionString", Emulator)), "set"));
        Assert.False(HawtaSettingsReader.LoopKeepsGate(Agent(("Enabled", "true"), ("KeepGate", "true")), "set"));
    }

    // ---- The cleanup

    [Fact]
    public void TheCleanup_HasCarefulDefaults_AndRefusesToDeleteAPublishInProgress()
    {
        Assert.Equal(new HawtaCleanupSettings(TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(45)), HawtaSettingsReader.ReadCleanup(Agent()));
        Assert.Equal(new HawtaCleanupSettings(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(60)),
            HawtaSettingsReader.ReadCleanup(Agent(("CadenceMinutes", "10"), ("MinimumAgeMinutes", "60"))));
        Assert.Contains("MinimumAgeMinutes", Refusal(() => HawtaSettingsReader.ReadCleanup(Agent(("MinimumAgeMinutes", "0")))));
        Assert.Contains("CadenceMinutes", Refusal(() => HawtaSettingsReader.ReadCleanup(Agent(("CadenceMinutes", "0")))));
    }

    // ---- The run log

    [Fact]
    public void TheRunLog_IsOffUnlessEnabled()
    {
        Assert.Null(HawtaSettingsReader.ReadRunLog(Agent(), Folder, Env()));
        Assert.Null(HawtaSettingsReader.ReadRunLog(Agent(("RunLog:Enabled", "false"), ("RunLog:Container", "log")), Folder, Env()));
    }

    [Fact]
    public void OnBlobs_TheRunLogUsesThePublishAccount_AndAContainerOfItsOwn()
    {
        var log = HawtaSettingsReader.ReadRunLog(
            Agent(("PublishConnectionString", Emulator), ("PublishContainer", "sets"), ("PublishPrefix", "a"), ("RunLog:Enabled", "true")),
            "az://sets/a", Env())!;

        Assert.Equal("az://hawta-run-log", Assert.IsType<BlobPublishStore>(log.Store).Root);
        // DuckDB has the publish credential already.
        Assert.Null(log.AzureConnectionString);
        Assert.Equal((TimeSpan.FromMinutes(5), 4_000, null), (log.Cadence, log.ErrorTextLimit, log.HostInstance));
    }

    [Fact]
    public void TheRunLog_TakesItsOwnPlaceCadenceAndLimit()
    {
        var log = HawtaSettingsReader.ReadRunLog(
            Agent(("PublishConnectionString", Emulator), ("RunLog:Enabled", "true"), ("RunLog:Container", "sets"), ("RunLog:Prefix", "runs"),
                ("RunLog:CadenceMinutes", "10"), ("RunLog:ErrorTextLimit", "500")),
            "az://sets", Env())!;

        Assert.Equal(("az://sets/runs", TimeSpan.FromMinutes(10), 500), (log.Store.Root, log.Cadence, log.ErrorTextLimit));
    }

    [Fact]
    public void ARunLogAccountOfItsOwn_IsGivenToDuckDb_AndNeverShown()
    {
        var log = HawtaSettingsReader.ReadRunLog(
            Agent(("PublishConnectionString", Emulator), ("RunLog:Enabled", "true"), ("RunLog:ConnectionString", Sas)), "az://sets", Env())!;

        Assert.Equal(("az://hawta-run-log", Sas), (log.Store.Root, log.AzureConnectionString));
    }

    [Fact]
    public void InAFolder_TheRunLogIsBesideThePublishedSet()
    {
        string Root(string publish, params (string, string?)[] values) =>
            Assert.IsType<LocalPublishStore>(HawtaSettingsReader.ReadRunLog(Agent([("RunLog:Enabled", "true"), .. values]), publish, Env())!.Store).Root;

        var beside = Path.Combine(Folder, "run-log");
        Assert.Equal(beside, Root(Path.Combine(Folder, "publish")));
        Assert.Equal(beside, Root(Path.Combine(Folder, "publish") + Path.DirectorySeparatorChar));
        Assert.Equal(Path.Combine(Folder, "log"), Root(Folder, ("RunLog:Directory", Path.Combine(Folder, "log"))));
    }

    [Fact]
    public void TheRunLog_NamesTheMachineOnAppService_AndRefusesWrongNumbers()
    {
        SnapshotRunLogOptions Log(Func<string, string?> environment, params (string, string?)[] values) =>
            HawtaSettingsReader.ReadRunLog(Agent([("RunLog:Enabled", "true"), .. values]), Folder, environment)!;

        Assert.Equal("machine-1", Log(Env(("WEBSITE_INSTANCE_ID", "machine-1"))).HostInstance);
        Assert.Null(Log(Env()).HostInstance);
        Assert.Contains("CadenceMinutes", Refusal(() => Log(Env(), ("RunLog:CadenceMinutes", "0"))));
        Assert.Contains("ErrorTextLimit", Refusal(() => Log(Env(), ("RunLog:ErrorTextLimit", "0"))));
    }

    // ---- DuckDB

    [Fact]
    public void Extensions_AreKeptOnTheMachinesOwnDisk_OnAppServiceOnly()
    {
        string? Directory(Func<string, string?> environment, string temp = "/temp", params (string, string?)[] values) =>
            HawtaSettingsReader.ReadExtensionDirectory(Agent(values), environment, () => temp);
        var appService = Env(("WEBSITE_INSTANCE_ID", "machine-1"), ("HOME", "/home"));

        Assert.Equal(Path.Combine("/temp", "hawta", "duckdb-extensions"), Directory(appService));
        // HOME is a shared folder on App Service, and an ordinary one on a developer's machine.
        Assert.Null(Directory(Env(("HOME", "/home/dev"))));
        Assert.Null(Directory(Env()));
        Assert.Null(Directory(appService, temp: ""));
        Assert.Equal("/set", Directory(appService, values: ("DuckDbExtensionDirectory", "/set")));
        Assert.Null(Directory(appService, values: ("DuckDbExtensionDirectory", "")));
    }

    [Fact]
    public void ShippedExtensions_AreUsedWhenTheBuildPutThemBesideTheApp()
    {
        var app = Directory.CreateTempSubdirectory("hawta-shipped-");
        try
        {
            Assert.Null(HawtaSettingsReader.ReadShippedExtensionDirectories(app.FullName));
            var shipped = app.CreateSubdirectory("duckdb-extensions");
            Assert.Equal(shipped.FullName, Assert.Single(HawtaSettingsReader.ReadShippedExtensionDirectories(app.FullName)!));
        }
        finally
        {
            app.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("  ", null)]
    [InlineData("2GB", "2GB")]
    [InlineData("1536MiB", "1536MiB")]
    [InlineData(" 2.5 gb ", "2.5 gb")]
    public void TheMemoryLimit_IsASizeWithAUnit(string? configured, string? expected) =>
        Assert.Equal(expected, HawtaSettingsReader.ReadMemoryLimit(Agent(("DuckDbMemoryLimit", configured))));

    [Theory]
    [InlineData("2")]
    [InlineData("2 gigs")]
    [InlineData("80%")]
    [InlineData("2GB'; DROP SCHEMA data; --")]
    public void AnotherMemoryLimit_IsRefused(string configured) =>
        Assert.Contains("Agent:DuckDbMemoryLimit", Refusal(() => HawtaSettingsReader.ReadMemoryLimit(Agent(("DuckDbMemoryLimit", configured)))));

    // ---- Sources

    [Fact]
    public void TheSourceChangeGate_IsOffUnlessEnabled_AndRefusesAnEndOfZero()
    {
        Assert.Null(HawtaSettingsReader.ReadSourceChangeGate(Agent()));
        Assert.NotNull(HawtaSettingsReader.ReadSourceChangeGate(Agent(("SourceChangeGate:Enabled", "true"))));
        Assert.Contains("Agent:SourceChangeGate:ReingestAfterHours", Refusal(() => HawtaSettingsReader.ReadSourceChangeGate(
            Agent(("SourceChangeGate:Enabled", "true"), ("SourceChangeGate:ReingestAfterHours", "0")))));
    }

    [Fact]
    public void PumpOverrides_AreReadBySourceKey_AndRefuseZero()
    {
        var overrides = HawtaSettingsReader.ReadPumpOverrides(Agent(("PumpOverrides:prices:BatchSize", "250"), ("PumpOverrides:prices:MaxInFlightRows", "26")));
        Assert.Equal((250, 26, null), (overrides["PRICES"].BatchSize, overrides["PRICES"].MaxInFlightRows, overrides["PRICES"].TimeLimitSeconds));
        Assert.Contains("Agent:PumpOverrides", Refusal(() =>
            HawtaSettingsReader.ReadPumpOverrides(Agent(("PumpOverrides:prices:TimeLimitSeconds", "0")))));
    }

    [Theory]
    [InlineData("Europe/Berlin")]
    [InlineData("W. Europe Standard Time")]
    public void QuietHours_TakeAnIanaOrAWindowsTimeZone(string zone)
    {
        var quiet = Quiet(("TimeZone", zone), ("Start", "22:00"), ("End", "08:00"), ("IntervalMinutes", "120"))!;

        Assert.Equal((new TimeOnly(22, 0), new TimeOnly(8, 0), TimeSpan.FromHours(2)), (quiet.Start, quiet.End, quiet.Interval));
        Assert.Equal(TimeSpan.FromHours(1), TimeZoneInfo.FindSystemTimeZoneById(quiet.TimeZoneId).BaseUtcOffset);
    }

    [Fact]
    public void QuietHours_AreOffWithoutTheirSection_AndRefuseWhatIsMissingOrWrong()
    {
        Assert.Null(Quiet());
        Assert.Null(Quiet(("TimeZone", "UTC"), ("Start", "22:00"), ("End", "08:00"))!.Interval);
        Assert.Null(Quiet(("Enabled", "false"), ("TimeZone", "UTC"), ("Start", "22:00"), ("End", "08:00")));

        Assert.Contains("Agent:Quiet", Refusal(() => Quiet(("TimeZone", "UTC"), ("Start", "22:00"))));
        Assert.Contains("Agent:Quiet", Refusal(() =>
            Quiet(("TimeZone", "UTC"), ("Start", "22:00"), ("End", "08:00"), ("IntervalMinutes", "0"))));
        Assert.Contains("Agent:Quiet", Refusal(() => Quiet(("TimeZone", "Nowhere/Never"), ("Start", "22:00"), ("End", "08:00"))));
    }

    private static SnapshotQuietHours? Quiet(params (string Key, string? Value)[] values) =>
        HawtaSettingsReader.ReadQuietHours(Agent([.. values.Select(value => ("Quiet:" + value.Key, value.Value))]).GetSection("Quiet"));
}
