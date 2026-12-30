using DuckDB.NET.Data;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace ShiftSoftware.ADP.Hawta.Hosting;

/// <summary>
/// Everything that a host decided before it starts its loop. Building it contacts no server and changes nothing on the
/// disk, so an app's tests can build it from the app's real settings files and compare it.
/// </summary>
public sealed class HawtaHostPlan
{
    private readonly ILogger logger;
    private readonly IHawtaEstate builder;

    private HawtaHostPlan(HawtaEstateContext context, IHawtaEstate builder, HawtaEstate estate)
    {
        this.builder = builder;
        Context = context;
        Estate = estate;
        logger = context.Logger;
    }

    public HawtaHostSettings Settings => Context.Settings;

    public HawtaEstate Estate { get; }

    /// <summary>The engine's options.</summary>
    public SnapshotAgentOptions Options => OptionsWith(Estate.ScopedPublishes);

    internal HawtaEstateContext Context { get; }

    /// <summary>Null when the loop must stay off. The log then says why.</summary>
    /// <param name="environment">Reads an environment variable. Null: the process's own.</param>
    public static HawtaHostPlan? Build(
        IConfiguration configuration, HawtaHostOptions options, IServiceProvider services, ILogger logger,
        Func<IHawtaEstate> estate, Func<string, string?>? environment = null) =>
        Build(configuration, options, services, logger, estate, environment, out _, out _);

    internal static HawtaHostPlan? Build(
        IConfiguration configuration, HawtaHostOptions options, IServiceProvider services, ILogger logger,
        Func<IHawtaEstate> estate, Func<string, string?>? environment, out IHawtaEstate? builder, out InvalidOperationException? refusal)
    {
        builder = null;
        refusal = null;
        var section = configuration.GetSection(options.Section);
        if (!section.GetValue("Enabled", false))
        {
            logger.LogInformation("{Host} is disabled ({Host}:Enabled): staying dark.", options.Section, options.Section);
            return null;
        }

        var settings = HawtaHostSettings.Read(configuration, options, environment);
        if (settings.WriteGate is null && !section.GetValue("AllowUngated", false))
        {
            logger.LogError(
                "{Host}:Enabled is set but no GateConnectionString is configured: refusing to run " +
                "ungated (two instances would corrupt the publish directory). Set the gate, or " +
                "{Host}:AllowUngated=true on a single-instance dev setup.", options.Section, options.Section);
            refusal = new InvalidOperationException(
                $"{options.Section} has no write gate: GateConnectionString is empty, and AllowUngated is not true.");
            return null;
        }

        foreach (var notice in settings.Notices)
            logger.Log(notice.Level, notice.Exception, "{Message}", notice.Message);

        var context = new HawtaEstateContext { Configuration = configuration, Settings = settings, Services = services, Logger = logger };
        builder = estate();
        var plan = new HawtaHostPlan(context, builder, builder.Build(context));
        plan.WarnAboutOtherLimits();
        return plan;
    }

    /// <summary>The sources that send documents.</summary>
    internal IEnumerable<SnapshotSource> Pumping => Estate.Registry.Sources
        .Where(source => source is { Enabled: true, ReplicationEnabled: true } && (source.Families is { Count: > 0 } || source.Destination is not null))
        .OrderBy(source => source.Key);

    // The start-up line shows the limits from the settings, and the engine uses the ones of the sources. The estate copies them,
    // but not always for a destination of its own: another service can need other limits, on purpose. An estate may use one key
    // for all sources of a table, so limits count as copied when they are those of any key.
    private void WarnAboutOtherLimits()
    {
        var overrides = Settings.PumpOverrides.Keys.ToDictionary(key => key, Settings.PumpLimitsFor);
        var others = Pumping
            .Where(source => source.Destination is null && !Settings.PumpLimitsFor(source.Key).AreUsedBy(source)
                             && !overrides.Values.Any(limits => limits.AreUsedBy(source)))
            .Select(source => source.Key)
            .ToList();
        if (others.Count > 0)
            logger.LogWarning(
                "{Host}: the estate gave these sources other limits for sending than BatchSize, MaxInFlightRows and PumpOverrides in " +
                "the settings: {Sources}.", Settings.Section.Path, string.Join(", ", others));

        var unused = overrides.Where(entry => !Estate.Registry.Sources.Any(entry.Value.AreUsedBy)).Select(entry => entry.Key).Order().ToList();
        if (unused.Count > 0)
            logger.LogWarning(
                "{Host}: no source uses the limits of these keys in PumpOverrides: {Keys}. Either no source has such a key, or the " +
                "estate did not copy its limits.", Settings.Section.Path, string.Join(", ", unused));
    }

    internal SnapshotAgentOptions OptionsWith(IReadOnlyList<SnapshotScopedPublish> scopedPublishes) => new()
    {
        Registry = Estate.Registry,
        ScopedPublishes = scopedPublishes,
        WriteDatabasePath = Settings.WriteDatabasePath,
        ExtensionDirectory = Settings.ExtensionDirectory,
        ExtensionDirectories = Settings.ShippedExtensionDirectories,
        // The same value as in the publish store: DuckDB writes the parquet files, and the store writes everything else.
        AzureConnectionString = Settings.PublishConnectionString,
        ConfigureStoreConnection = Configure,
        PublishDirectory = Settings.PublishDirectory,
        PublishStore = Settings.PublishStore,
        SnapshotName = Settings.SnapshotName,
        PublishCadence = Settings.PublishCadence,
        KeepPublishes = Settings.KeepPublishes,
        DryRun = Settings.DryRun,
        MaxPumpBatchesPerCycle = Settings.MaxPumpBatchesPerCycle,
        IngestDegree = Settings.IngestDegree,
        IngestMaxBufferedRows = Settings.IngestMaxBufferedRows,
        IngestMaxPerConcurrencyGroup = Settings.IngestMaxPerConcurrencyGroup,
        WriteGate = Settings.WriteGate,
        KeepGate = Settings.KeepGate,
        CleanupCadence = Settings.CleanupCadence,
        CleanupMinimumAge = Settings.CleanupMinimumAge,
        OnEvent = Report,
        RunLog = Settings.RunLog,
    };

    // The memory limit goes first, before anything touches data.
    private void Configure(DuckDBConnection connection)
    {
        if (Settings.MemoryLimit is { } limit)
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"SET memory_limit = '{limit}'";
            command.ExecuteNonQuery();
        }

        Estate.ConfigureConnection?.Invoke(connection);
    }

    private void Report(SnapshotAgentEvent agentEvent)
    {
        Log(agentEvent);
        try
        {
            builder.OnEvent(agentEvent);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "{Host}: the estate's own OnEvent failed. The loop goes on.", Settings.Section.Path);
        }
    }

    private void Log(SnapshotAgentEvent agentEvent) => logger.Log(
        agentEvent.Level switch
        {
            SnapshotAgentEventLevel.Error => LogLevel.Error,
            SnapshotAgentEventLevel.Warning => LogLevel.Warning,
            _ => LogLevel.Information,
        },
        agentEvent.Exception,
        "{Host}{Source}: {Message}",
        Settings.Section.Path,
        agentEvent.SourceKey is null ? "" : $" [{agentEvent.SourceKey}]",
        agentEvent.Message);
}
