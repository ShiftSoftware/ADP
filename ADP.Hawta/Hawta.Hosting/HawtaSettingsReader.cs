using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;

namespace ShiftSoftware.ADP.Hawta.Hosting;

/// <summary>Limits for the documents of one source or of one table. Null: the next entry that counts, see <see cref="HawtaHostSettings.PumpLimitsFor"/>.</summary>
public sealed record HawtaPumpLimits(int? BatchSize = null, int? MaxInFlightRows = null, int? TimeLimitSeconds = null);

/// <summary>
/// The limits that count for one source: for its <see cref="SnapshotSource.ReplicationBatchSize"/>,
/// <see cref="SnapshotSource.ReplicationMaxInFlightRows"/> and <see cref="SnapshotSource.ReplicationTimeLimit"/>.
/// </summary>
public sealed class HawtaSourceLimits
{
    internal HawtaSourceLimits()
    {
    }

    public required int BatchSize { get; init; }
    public required int MaxInFlightRows { get; init; }

    /// <summary>Null: the settings name none, so the estate may set its own.</summary>
    public required TimeSpan? TimeLimit { get; init; }

    internal bool AreUsedBy(SnapshotSource source) =>
        source.ReplicationBatchSize == BatchSize && source.ReplicationMaxInFlightRows == MaxInFlightRows
        && (TimeLimit is null || source.ReplicationTimeLimit == TimeLimit);
}

/// <summary>
/// Reads one group of settings at a time. A part of the app that needs only one of them, such as a report that reads the
/// published set, uses these and not <see cref="HawtaHostSettings.Read"/>: a mistake in another setting then stops the loop
/// only. A wrong value throws an <see cref="InvalidOperationException"/> that names the setting.
/// </summary>
public static partial class HawtaSettingsReader
{
    /// <summary>The run log's container when the section names none. The engine never creates a container.</summary>
    public const string DefaultRunLogContainer = "hawta-run-log";

    /// <summary>
    /// Where the loop publishes: a blob container when <c>PublishConnectionString</c> is set, and otherwise a folder.
    /// </summary>
    /// <param name="defaultDirectory">The folder when <c>PublishDirectory</c> is not set.</param>
    /// <param name="publishDirectory">The place by name, for logs and run records. It never carries a credential.</param>
    public static PublishStore ReadPublishStore(IConfigurationSection section, string? defaultDirectory, out string publishDirectory)
    {
        var connectionString = section.GetValue<string?>("PublishConnectionString", null);
        if (!string.IsNullOrWhiteSpace(connectionString))
        {
            var container = section.GetValue<string?>("PublishContainer", null);
            if (string.IsNullOrWhiteSpace(container))
                throw new InvalidOperationException(
                    $"{section.Path}:PublishConnectionString is set but {section.Path}:PublishContainer is not. " +
                    "Refusing to guess a container name: publishing into the wrong one would hand consumers " +
                    "a set they cannot see, or overwrite somebody else's.");

            var store = new BlobPublishStore(connectionString, container, section.GetValue<string?>("PublishPrefix", null));
            publishDirectory = store.Root;
            return store;
        }

        publishDirectory = section.GetValue<string?>("PublishDirectory", null)
            ?? defaultDirectory
            ?? throw new InvalidOperationException(
                $"{section.Path} names no place to publish to: set PublishConnectionString with PublishContainer, or PublishDirectory.");
        return new LocalPublishStore(publishDirectory);
    }

    /// <summary>The write gate, or null when <c>GateConnectionString</c> is not set. Everything that takes or checks the gate must read it here.</summary>
    /// <param name="forTheLoop">
    /// Only the loop may take the gate over after a holder ended without handing it back: each of its sends has a time limit
    /// well below the wait.
    /// </param>
    public static SnapshotWriteGateOptions? ReadWriteGate(IConfigurationSection section, string gateName, bool forTheLoop = false)
    {
        var connectionString = section.GetValue<string?>("GateConnectionString", null);
        if (string.IsNullOrWhiteSpace(connectionString))
            return null;

        var maxSelfRecoveries = section.GetValue<int?>("GateMaxSelfRecoveriesInARow", null);
        if (maxSelfRecoveries < 0)
            throw new InvalidOperationException(
                $"{section.Path}:GateMaxSelfRecoveriesInARow cannot be negative. Set 0 to switch taking back off, " +
                "or remove the key to keep the engine's default.");

        var takeOverAfterMinutes = section.GetValue("GateTakeOverAfterMinutes", 5);
        if (takeOverAfterMinutes is < 0 or > 0 and < 5)
            throw new InvalidOperationException(
                $"{section.Path}:GateTakeOverAfterMinutes must be 0 (off) or at least 5: everything that the old holder sent " +
                "before it noticed that it lost the gate must have ended by then.");

        var maxSilentEnds = section.GetValue("GateMaxSilentEndsIn24Hours", 5);
        if (maxSilentEnds < 1)
            throw new InvalidOperationException($"{section.Path}:GateMaxSilentEndsIn24Hours must be at least 1.");

        TimeSpan? takeOverAfter = forTheLoop && takeOverAfterMinutes > 0 ? TimeSpan.FromMinutes(takeOverAfterMinutes) : null;
        return maxSelfRecoveries is { } max
            ? new SnapshotWriteGateOptions
            {
                ConnectionString = connectionString, GateName = gateName, MaxSelfRecoveriesInARow = max,
                TakeOverAfter = takeOverAfter, MaxSilentEndsIn24Hours = maxSilentEnds,
            }
            : new SnapshotWriteGateOptions
            {
                ConnectionString = connectionString, GateName = gateName,
                TakeOverAfter = takeOverAfter, MaxSilentEndsIn24Hours = maxSilentEnds,
            };
    }

    /// <summary>
    /// Whether the loop keeps the write gate until its process ends: <c>KeepGate</c>, as far as the gate allows it. A cleanup
    /// job of the app asks this, because it can never take a gate that the loop keeps.
    /// </summary>
    public static bool LoopKeepsGate(IConfigurationSection section, string gateName) =>
        section.GetValue("Enabled", false)
        && section.GetValue("KeepGate", false)
        && ReadWriteGate(section, gateName, forTheLoop: true)?.TakeOverAfter is not null;

    /// <summary>How often old published files are deleted, and how old they must be, from <see cref="HawtaHostOptions.CleanupSection"/>.</summary>
    public static HawtaCleanupSettings ReadCleanup(IConfigurationSection cleanupSection)
    {
        var minimumAgeMinutes = cleanupSection.GetValue("MinimumAgeMinutes", 45);
        if (minimumAgeMinutes < 1)
            throw new InvalidOperationException(
                $"{cleanupSection.Path}:MinimumAgeMinutes must be at least 1. A publish writes its manifest last, so without an " +
                "age floor a cleanup cannot tell a publish in progress from files that nobody needs, and it would delete the " +
                "set that is being written. The floor also protects a consumer that is reading.");

        var cadenceMinutes = cleanupSection.GetValue("CadenceMinutes", 30);
        if (cadenceMinutes < 1)
            throw new InvalidOperationException($"{cleanupSection.Path}:CadenceMinutes must be at least 1.");

        return new(TimeSpan.FromMinutes(cadenceMinutes), TimeSpan.FromMinutes(minimumAgeMinutes));
    }

    /// <summary>
    /// The run log, or null unless <c>RunLog:Enabled</c> is true. With a connection string (its own, or the publish one) it
    /// goes to a container of its own, and otherwise to <c>RunLog:Directory</c> or a <c>run-log</c> folder beside the
    /// published set. It is never inside the published set by default, which has its own cleanup.
    /// </summary>
    /// <param name="environment">Reads an environment variable. Null: the process's own.</param>
    public static SnapshotRunLogOptions? ReadRunLog(
        IConfigurationSection section, string publishDirectory, Func<string, string?>? environment = null)
    {
        var runLog = section.GetSection("RunLog");
        if (!runLog.GetValue("Enabled", false))
            return null;

        var cadenceMinutes = runLog.GetValue("CadenceMinutes", 5);
        if (cadenceMinutes < 1)
            throw new InvalidOperationException($"{runLog.Path}:CadenceMinutes must be at least 1.");

        var errorTextLimit = runLog.GetValue("ErrorTextLimit", 4_000);
        if (errorTextLimit < 1)
            throw new InvalidOperationException($"{runLog.Path}:ErrorTextLimit must be at least 1.");

        var instance = (environment ?? Environment.GetEnvironmentVariable)(AppServiceInstance);
        var ownConnectionString = runLog.GetValue<string?>("ConnectionString", null);
        var connectionString = string.IsNullOrWhiteSpace(ownConnectionString)
            ? section.GetValue<string?>("PublishConnectionString", null)
            : ownConnectionString;

        PublishStore store;
        if (!string.IsNullOrWhiteSpace(connectionString))
        {
            var container = runLog.GetValue<string?>("Container", null);
            store = new BlobPublishStore(
                connectionString,
                string.IsNullOrWhiteSpace(container) ? DefaultRunLogContainer : container,
                runLog.GetValue<string?>("Prefix", null));
        }
        else
        {
            var directory = runLog.GetValue<string?>("Directory", null);
            if (string.IsNullOrWhiteSpace(directory))
            {
                var trimmed = Path.TrimEndingDirectorySeparator(publishDirectory);
                var parent = PublishPath.DirectoryName(trimmed);
                directory = PublishPath.Combine(string.IsNullOrEmpty(parent) ? trimmed : parent, "run-log");
            }

            store = new LocalPublishStore(directory);
        }

        return new SnapshotRunLogOptions
        {
            Store = store,
            // DuckDB holds the publish credential already. It needs this one only when the run log has its own.
            AzureConnectionString = string.IsNullOrWhiteSpace(ownConnectionString) ? null : ownConnectionString,
            Cadence = TimeSpan.FromMinutes(cadenceMinutes),
            ErrorTextLimit = errorTextLimit,
            HostInstance = string.IsNullOrWhiteSpace(instance) ? null : instance,
        };
    }

    /// <summary>
    /// Where DuckDB keeps the extensions that it downloads: <c>DuckDbExtensionDirectory</c>, or on App Service a folder on the
    /// machine's own disk. Null: DuckDB's own folder, which is right on a developer's machine. An empty setting gives null
    /// everywhere.
    /// <para>Never a folder that machines share, such as <c>%HOME%</c> on App Service: an install is not atomic, so several
    /// processes that install at once break each other's files.</para>
    /// </summary>
    public static string? ReadExtensionDirectory(
        IConfigurationSection section, Func<string, string?>? environment = null, Func<string>? temporaryDirectory = null)
    {
        if (section.GetValue<string?>("DuckDbExtensionDirectory", null) is { } configured)
            return string.IsNullOrWhiteSpace(configured) ? null : configured;

        if (!IsAppService(environment))
            return null;

        // Not LocalApplicationData: on App Service Linux that is under HOME, which is the shared folder.
        var temp = (temporaryDirectory ?? Path.GetTempPath)();
        return string.IsNullOrWhiteSpace(temp) ? null : Path.Combine(temp, "hawta", "duckdb-extensions");
    }

    /// <summary>
    /// The extensions that the build put beside the app (see the package's build file), or null when there are none. DuckDB
    /// then downloads what it needs.
    /// </summary>
    public static IReadOnlyList<string>? ReadShippedExtensionDirectories(string? appDirectory = null)
    {
        var root = Path.Combine(appDirectory ?? AppContext.BaseDirectory, "duckdb-extensions");
        return Directory.Exists(root) ? [root] : null;
    }

    /// <summary>
    /// DuckDB's <c>DuckDbMemoryLimit</c>, for example <c>2GB</c>, or null for DuckDB's own limit of 80% of the machine's
    /// memory. That is too much in a web app: IIS ends the process when the machine is nearly full, also in the middle of a
    /// cycle. With a limit, DuckDB writes to its temporary folder instead.
    /// </summary>
    public static string? ReadMemoryLimit(IConfigurationSection section)
    {
        var configured = section.GetValue<string?>("DuckDbMemoryLimit", null);
        if (string.IsNullOrWhiteSpace(configured))
            return null;

        return MemorySize().IsMatch(configured)
            ? configured.Trim()
            : throw new InvalidOperationException(
                $"{section.Path}:DuckDbMemoryLimit '{configured}' is not a size with a unit " +
                "(KB, MB, GB, TB, KiB, MiB, GiB or TiB), e.g. \"2GB\".");
    }

    /// <summary>Whether unchanged files are skipped (<c>SourceChangeGate:Enabled</c>), or null to read every file in every cycle.</summary>
    public static SourceChangeGate? ReadSourceChangeGate(IConfigurationSection section)
    {
        var gate = section.GetSection("SourceChangeGate");
        if (!gate.GetValue("Enabled", false))
            return null;

        var hours = gate.GetValue<double?>("ReingestAfterHours", null);
        if (hours is <= 0)
            throw new InvalidOperationException(
                $"{gate.Path}:ReingestAfterHours must be greater than zero. Omit the key " +
                "entirely to never expire a stamp, which is the default.");

        return new SourceChangeGate(hours is { } bound ? TimeSpan.FromHours(bound) : null);
    }

    /// <summary>
    /// Quiet hours from a section with <c>TimeZone</c>, <c>Start</c>, <c>End</c> and, when some reads go on,
    /// <c>IntervalMinutes</c>. Null when the section is absent or its <c>Enabled</c> is false: an environment variable can
    /// switch the hours off, but it cannot remove the section.
    /// </summary>
    /// <param name="findTimeZone">
    /// Finds a time zone by its id and the name of the setting. Null: <see cref="FindTimeZone"/>.
    /// </param>
    public static SnapshotQuietHours? ReadQuietHours(IConfigurationSection section, Func<string, string, TimeZoneInfo>? findTimeZone = null)
    {
        if (!section.Exists() || !section.GetValue("Enabled", true))
            return null;

        var zone = section.GetValue<string?>("TimeZone", null);
        if (string.IsNullOrWhiteSpace(zone)
            || !TimeOnly.TryParse(section.GetValue<string?>("Start", null), CultureInfo.InvariantCulture, out var start)
            || !TimeOnly.TryParse(section.GetValue<string?>("End", null), CultureInfo.InvariantCulture, out var end))
            throw new InvalidOperationException(
                $"{section.Path} needs TimeZone, Start and End, for example " +
                "{ \"TimeZone\": \"Europe/Berlin\", \"Start\": \"22:00\", \"End\": \"08:00\", \"IntervalMinutes\": 120 }.");

        var minutes = section.GetValue<int?>("IntervalMinutes", null);
        if (minutes is <= 0)
            throw new InvalidOperationException(
                $"{section.Path}:IntervalMinutes must be positive. Leave it out for no reads in the quiet hours.");

        var timeZone = (findTimeZone ?? FindTimeZone)(zone, $"{section.Path}:TimeZone");
        return new SnapshotQuietHours(timeZone.Id, start, end, minutes is { } interval ? TimeSpan.FromMinutes(interval) : null);
    }

    /// <summary>A time zone by its IANA id or its Windows id, on any system.</summary>
    public static TimeZoneInfo FindTimeZone(string id, string setting)
    {
        if (TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone)
            || TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out var windowsId) && TimeZoneInfo.TryFindSystemTimeZoneById(windowsId, out zone)
            || TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out var ianaId) && TimeZoneInfo.TryFindSystemTimeZoneById(ianaId, out zone))
            return zone;

        throw new InvalidOperationException($"{setting} '{id}' is not a time zone that this machine knows. Use an IANA id or a Windows id.");
    }

    /// <summary>
    /// <c>PumpOverrides</c>: for a source's key, its own <c>BatchSize</c>, <c>MaxInFlightRows</c> and <c>TimeLimitSeconds</c>.
    /// The key can also be the name of a table, for all sources of that table. A table with several sources needs that one: with
    /// other limits for one of them, the registry refuses the table, and the loop stays off. For a table with one source, the
    /// source's own key wins, value by value.
    /// </summary>
    public static IReadOnlyDictionary<string, HawtaPumpLimits> ReadPumpOverrides(IConfigurationSection section)
    {
        var overrides = new Dictionary<string, HawtaPumpLimits>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in section.GetSection("PumpOverrides").GetChildren())
        {
            var limits = new HawtaPumpLimits(
                entry.GetValue<int?>("BatchSize", null),
                entry.GetValue<int?>("MaxInFlightRows", null),
                entry.GetValue<int?>("TimeLimitSeconds", null));

            if (limits.BatchSize <= 0 || limits.MaxInFlightRows <= 0 || limits.TimeLimitSeconds <= 0)
                throw new InvalidOperationException(
                    $"{entry.Path}: BatchSize, MaxInFlightRows and TimeLimitSeconds must be positive when set.");

            overrides[entry.Key] = limits;
        }

        return overrides;
    }

    // Only App Service sets this. HOME is no sign of it: developers' machines set it too.
    internal static bool IsAppService(Func<string, string?>? environment) =>
        !string.IsNullOrEmpty((environment ?? Environment.GetEnvironmentVariable)(AppServiceInstance));

    private const string AppServiceInstance = "WEBSITE_INSTANCE_ID";

    [GeneratedRegex(@"^\s*\d+(\.\d+)?\s*(KB|MB|GB|TB|KiB|MiB|GiB|TiB)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MemorySize();
}
