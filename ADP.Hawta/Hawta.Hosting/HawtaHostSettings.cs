using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace ShiftSoftware.ADP.Hawta.Hosting;

/// <summary>
/// The settings of one loop, read and checked. They are in <see cref="HawtaHostOptions.Section"/>:
/// <code>
/// {
///   "Enabled": false,                // the main switch
///   "DryRun": true,                  // read and publish, but write nothing to Cosmos
///   "SnapshotName": null,            // the published set and the write gate
///
///   "WriteDatabasePath": null,       // default: %LOCALAPPDATA%/hawta/. The machine's own disk, never a share
///   "WipeOnStart": false,            // delete the write database at each start: the published set and the sources rebuild it.
///                                    //   Refused outside the machine's own disk
///   "DuckDbMemoryLimit": null,       // for example "2GB". Set it in a web app
///   "DuckDbExtensionDirectory": null,
///
///   "PublishConnectionString": null, // publish to blobs, with PublishContainer and PublishPrefix
///   "PublishDirectory": null,        // or to a folder
///   "PublishCadenceSeconds": 60,
///   "KeepPublishes": 3,              // at least 2
///
///   "GateConnectionString": null,    // the write gate, in blob storage. Needed unless AllowUngated
///   "AllowUngated": false,           // for development only
///   "GateMaxSelfRecoveriesInARow": null, // how often in a row this process may take back its own gate. 0: never
///   "GateTakeOverAfterMinutes": 5,   // the next process takes over this long after a holder ended silently. 0: a person resets it
///   "GateMaxSilentEndsIn24Hours": 5, // at this silent end no process takes over any more
///   "KeepGate": false,               // keep the gate until the process ends. The loop then also deletes old published files
///
///   "BatchSize": 1000,               // the documents that one table sends at a time
///   "MaxInFlightRows": 1,
///   "MaxPumpBatchesPerCycle": 100,
///   "PumpOverrides": {},             // by source key or table name: { "BatchSize": n, "MaxInFlightRows": n, "TimeLimitSeconds": n }
///
///   "IngestDegree": 8,               // sources read at the same time. 1: one after the other
///   "IngestMaxBufferedRows": 100000,
///   "IngestMaxPerConcurrencyGroup": 2, // of these, for one server
///
///   "RunLog": { "Enabled": false, "CadenceMinutes": 5, "ErrorTextLimit": 4000, "Container": "hawta-run-log",
///               "Prefix": null, "ConnectionString": null, "Directory": null }
/// }
/// </code>
/// Containers must exist: the engine never creates one.
/// </summary>
// A class and not a record: the text of a record would show the connection strings.
public sealed class HawtaHostSettings
{
    private HawtaHostSettings()
    {
    }

    public required IConfigurationSection Section { get; init; }
    public required string SnapshotName { get; init; }
    public required bool DryRun { get; init; }

    public required string WriteDatabasePath { get; init; }
    public required string? MemoryLimit { get; init; }
    public required string? ExtensionDirectory { get; init; }
    public required IReadOnlyList<string>? ShippedExtensionDirectories { get; init; }

    public required PublishStore PublishStore { get; init; }
    public required string PublishDirectory { get; init; }
    public required string? PublishConnectionString { get; init; }
    public required TimeSpan PublishCadence { get; init; }
    public required int KeepPublishes { get; init; }

    public required SnapshotWriteGateOptions? WriteGate { get; init; }

    /// <summary>Whether the loop keeps the write gate between its cycles.</summary>
    public required bool KeepGate { get; init; }

    public required TimeSpan CleanupCadence { get; init; }
    public required TimeSpan CleanupMinimumAge { get; init; }

    public required int BatchSize { get; init; }
    public required int MaxInFlightRows { get; init; }
    public required int MaxPumpBatchesPerCycle { get; init; }
    public required IReadOnlyDictionary<string, HawtaPumpLimits> PumpOverrides { get; init; }

    /// <summary>
    /// The limits of one source. Each value comes from the entry with the source's key in <see cref="PumpOverrides"/>, else from
    /// the one with the table's name, else from the loop's own limits.
    /// </summary>
    public HawtaSourceLimits PumpLimitsFor(string sourceKey, SnapshotTableDefinition table)
    {
        var own = PumpOverrides.GetValueOrDefault(sourceKey);
        var all = PumpOverrides.GetValueOrDefault(table.Name);
        return new HawtaSourceLimits
        {
            BatchSize = own?.BatchSize ?? all?.BatchSize ?? BatchSize,
            MaxInFlightRows = own?.MaxInFlightRows ?? all?.MaxInFlightRows ?? MaxInFlightRows,
            TimeLimit = (own?.TimeLimitSeconds ?? all?.TimeLimitSeconds) is { } seconds ? TimeSpan.FromSeconds(seconds) : null,
        };
    }

    public required int IngestDegree { get; init; }
    public required int IngestMaxBufferedRows { get; init; }
    public required int IngestMaxPerConcurrencyGroup { get; init; }

    public required SnapshotRunLogOptions? RunLog { get; init; }

    /// <summary>
    /// Whether a source may read between the cycles (<see cref="SnapshotSource.ReadBetweenCycles"/>): only while no other
    /// process can work, so with a kept gate, or without any gate.
    /// </summary>
    public bool AllowsReadsBetweenCycles => WriteGate is null || KeepGate;

    /// <summary>What a person should know about these settings. The host writes it to the log.</summary>
    public required IReadOnlyList<HawtaSettingsNotice> Notices { get; init; }

    /// <summary>Whether each start deletes the write database. The reason is in the start-up log.</summary>
    public bool WipesWriteDatabase => WipeOnStart.Wipe;

    internal WipeOnStart WipeOnStart { get; private init; } = null!;

    /// <summary>
    /// Reads and checks everything. It contacts no server and changes nothing on the disk. A wrong value throws an
    /// <see cref="InvalidOperationException"/> that names the setting.
    /// </summary>
    /// <param name="environment">Reads an environment variable. Null: the process's own.</param>
    public static HawtaHostSettings Read(
        IConfiguration configuration, HawtaHostOptions options, Func<string, string?>? environment = null)
    {
        var section = configuration.GetSection(options.Section);
        var notices = new List<HawtaSettingsNotice>();

        var batchSize = section.GetValue("BatchSize", 1000);
        var maxInFlightRows = section.GetValue("MaxInFlightRows", 1);
        var maxPumpBatchesPerCycle = section.GetValue("MaxPumpBatchesPerCycle", 100);
        if (batchSize <= 0 || maxInFlightRows <= 0 || maxPumpBatchesPerCycle <= 0)
            throw new InvalidOperationException(
                $"{section.Path}:BatchSize, MaxInFlightRows and MaxPumpBatchesPerCycle must all be positive.");

        var ingestDegree = section.GetValue("IngestDegree", 8);
        var ingestMaxBufferedRows = section.GetValue("IngestMaxBufferedRows", 100_000);
        var ingestMaxPerConcurrencyGroup = section.GetValue("IngestMaxPerConcurrencyGroup", 2);
        if (ingestDegree <= 0 || ingestMaxBufferedRows <= 0 || ingestMaxPerConcurrencyGroup <= 0)
            throw new InvalidOperationException(
                $"{section.Path}:IngestDegree, IngestMaxBufferedRows and IngestMaxPerConcurrencyGroup must all " +
                "be positive. Set IngestDegree to 1 to fetch one source at a time.");

        var snapshotName = section.GetValue("SnapshotName", options.DefaultSnapshotName)!;
        var writeGate = HawtaSettingsReader.ReadWriteGate(section, snapshotName, forTheLoop: true);

        // A wrong combination, also on the way back from a step, must not stop the loop.
        var keepGate = section.GetValue("KeepGate", false);
        if (keepGate && writeGate?.TakeOverAfter is null)
        {
            notices.Add(new(LogLevel.Error,
                $"{section.Path}:KeepGate is on, but taking the write gate over is off ({section.Path}:GateTakeOverAfterMinutes " +
                "is 0, or there is no gate). KeepGate needs the take-over, so it stays off: the loop hands the gate back " +
                "after each cycle."));
            keepGate = false;
        }

        var publishStore = HawtaSettingsReader.ReadPublishStore(
            section, options.DefaultPublishDirectory?.Invoke(configuration), out var publishDirectory);
        var localRoots = WipeOnStart.LocalRoots(OperatingSystem.IsLinux() && HawtaSettingsReader.IsAppService(environment));
        var writeDatabasePath = section.GetValue<string?>("WriteDatabasePath", null)
            ?? Path.Combine(localRoots[0], "hawta", options.DefaultWriteDatabaseFile);
        var memoryLimit = HawtaSettingsReader.ReadMemoryLimit(section);
        notices.Add(new(LogLevel.Information, $"{section.Path} DuckDB memory limit: {memoryLimit ?? "<DuckDB default, 80% of RAM>"}."));

        var cleanup = DefaultCleanup;
        if (keepGate)
        {
            try
            {
                cleanup = HawtaSettingsReader.ReadCleanup(configuration.GetSection(options.CleanupSection));
            }
            catch (InvalidOperationException exception)
            {
                notices.Add(new(LogLevel.Error,
                    $"The {options.CleanupSection} settings are wrong, so the loop's own cleanup uses its defaults.", exception));
            }

            notices.Add(new(LogLevel.Information,
                $"The loop keeps the write gate ({section.Path}:KeepGate), so it cleans up the set that it publishes itself: every " +
                $"{cleanup.Cadence.TotalMinutes} minutes, the files that no kept publish names and that are older than " +
                $"{cleanup.MinimumAge.TotalMinutes} minutes."));
        }

        return new HawtaHostSettings
        {
            Section = section,
            SnapshotName = snapshotName,
            DryRun = section.GetValue("DryRun", true),
            WriteDatabasePath = writeDatabasePath,
            WipeOnStart = WipeOnStart.Read(section, writeDatabasePath, localRoots),
            MemoryLimit = memoryLimit,
            ExtensionDirectory = HawtaSettingsReader.ReadExtensionDirectory(section, environment),
            ShippedExtensionDirectories = HawtaSettingsReader.ReadShippedExtensionDirectories(),
            PublishStore = publishStore,
            PublishDirectory = publishDirectory,
            PublishConnectionString = section.GetValue<string?>("PublishConnectionString", null),
            PublishCadence = TimeSpan.FromSeconds(section.GetValue("PublishCadenceSeconds", 60)),
            KeepPublishes = section.GetValue("KeepPublishes", 3),
            WriteGate = writeGate,
            KeepGate = keepGate,
            CleanupCadence = cleanup.Cadence,
            CleanupMinimumAge = cleanup.MinimumAge,
            BatchSize = batchSize,
            MaxInFlightRows = maxInFlightRows,
            MaxPumpBatchesPerCycle = maxPumpBatchesPerCycle,
            PumpOverrides = HawtaSettingsReader.ReadPumpOverrides(section),
            IngestDegree = ingestDegree,
            IngestMaxBufferedRows = ingestMaxBufferedRows,
            IngestMaxPerConcurrencyGroup = ingestMaxPerConcurrencyGroup,
            RunLog = HawtaSettingsReader.ReadRunLog(section, publishDirectory, environment),
            Notices = notices,
        };
    }

    private static readonly HawtaCleanupSettings DefaultCleanup = new(TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(45));
}

/// <summary>How often old published files are deleted, and how old they must be.</summary>
public sealed record HawtaCleanupSettings(TimeSpan Cadence, TimeSpan MinimumAge);

/// <summary>One message about the settings, for the log.</summary>
public sealed record HawtaSettingsNotice(LogLevel Level, string Message, Exception? Exception = null);
