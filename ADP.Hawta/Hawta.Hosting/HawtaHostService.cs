using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ShiftSoftware.ADP.Hawta.Hosting;

/// <summary>
/// Runs one loop inside an app. Nothing that goes wrong here may stop the app: a wrong setting or a failed start is logged,
/// and the loop stays off.
/// </summary>
internal sealed class HawtaHostService(
    IConfiguration configuration,
    HawtaHostOptions options,
    IServiceProvider services,
    IHostApplicationLifetime lifetime,
    HawtaPlacesInUse places,
    HawtaHostStatus status,
    ILogger logger,
    Func<IHawtaEstate> estate) : BackgroundService
{
    private readonly string host = options.Section;
    private SnapshotAgentLoop? loop;

    /// <summary>How long the host waits before it tries a step of its start again. Tests make it shorter.</summary>
    internal TimeSpan RetryAfter { get; set; } = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Off the app's start-up path first: from here on, an exception cannot reach it.
        await Task.Yield();

        // The loop stops when the app begins to stop, and not only at stoppingToken: ASP.NET cancels that one after the running
        // web requests have ended, and the platform may end the process before that. Stopped at once, the loop hands the write
        // gate back, so the next process needs no wait.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, lifetime.ApplicationStopping);
        var errors = DescribingLogger.BeforeAnythingIsRead(logger);
        try
        {
            status.Set(HawtaHostState.Starting);
            if (HawtaHostPlan.Build(configuration, options, services, logger, estate, environment: null, out var builder, out var refusal) is { } plan)
            {
                places.Take(host, plan.Settings);
                Directory.CreateDirectory(Path.GetDirectoryName(plan.Settings.WriteDatabasePath)!);
                errors = logger;
                await RunAsync(plan, builder!, stop.Token);
                status.Set(HawtaHostState.Stopped);
            }
            else
            {
                status.Set(refusal is null ? HawtaHostState.Off : HawtaHostState.Failed, refusal);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // Normal shutdown.
            status.Set(HawtaHostState.Stopped);
        }
        catch (Exception exception)
        {
            status.Set(HawtaHostState.Failed, exception);
            errors.LogError(exception,
                "{Host} failed to start and is staying DARK (the app itself is unaffected). " +
                "Fix the configuration/environment and restart to bring the agent up.", host);
        }
    }

    private async Task RunAsync(HawtaHostPlan plan, IHawtaEstate estateBuilder, CancellationToken stoppingToken)
    {
        var settings = plan.Settings;

        // Wait for the publish place, however long that takes. Nothing is deleted or half started yet, so this is the safe place
        // to wait. A place that cannot be reached would otherwise look like one where nothing was ever published.
        await UntilItWorksAsync(
            () =>
            {
                settings.PublishStore.EnsureReady();
                return Task.CompletedTask;
            },
            exception => logger.LogWarning(exception,
                "{Host}: publish tier not reachable yet ({Destination}), retrying in 30s. " +
                "The agent boots only against a reachable tier; it never half-starts.",
                host, settings.PublishDirectory),
            stoppingToken);

        await UntilItWorksAsync(
            () => estateBuilder.PrepareAsync(plan.Estate, plan.Context, stoppingToken),
            exception => logger.LogError(exception,
                "{Host}: the estate could not prepare itself, retrying in 30s. The loop has not started yet.", host),
            stoppingToken);

        Wipe(settings);

        (loop, var scopedPublishes) = MakeLoop(
            plan.Estate.ScopedPublishes,
            sets => new SnapshotAgentLoop(plan.OptionsWith(sets), plan.Estate.Cosmos),
            (refused, exception) => logger.LogError(exception,
                "{Host}: the scoped publish '{SnapshotName}' is misconfigured and is switched OFF for this run. {Message}",
                host, refused.SnapshotName, exception.Message));

        status.Watch(loop);
        LogStart(plan, scopedPublishes, loop.BootId);
        estateBuilder.OnStarting(plan.Estate, plan.Context);
        status.Set(HawtaHostState.Running);

        // The app's start never waits for the first cycle.
        await Task.Yield();
        await loop.RunAsync(stoppingToken);
    }

    // A step of the start that depends on a server. A short outage must not leave the loop off until a person restarts the app.
    private async Task UntilItWorksAsync(Func<Task> step, Action<Exception> report, CancellationToken stoppingToken)
    {
        while (true)
        {
            try
            {
                await step();
                stoppingToken.ThrowIfCancellationRequested();
                status.Set(HawtaHostState.Starting);
                return;
            }
            catch (Exception exception)
            {
                // First the stop of the app: a database client can answer it with an exception type of its own.
                stoppingToken.ThrowIfCancellationRequested();
                status.Set(HawtaHostState.Starting, exception);
                report(exception);
            }

            await Task.Delay(RetryAfter, stoppingToken);
        }
    }

    /// <summary>
    /// Deletes the write database of the last run, when the settings allow it. Every start is then the same: the published
    /// set and the sources rebuild everything, and nothing that already reached a destination is sent again.
    /// </summary>
    private void Wipe(HawtaHostSettings settings)
    {
        var path = settings.WriteDatabasePath;
        if (!settings.WipeOnStart.Wipe)
        {
            logger.LogWarning(
                "{Host}: NOT wiping the write DB at {WriteDb}: {Guard}. This start is WARM if a " +
                "write DB already exists, so residency does not re-evaluate. Production must set " +
                "{Host}:WipeOnStart=true with the write DB on instance-local disk.",
                host, path, settings.WipeOnStart.Reason, host);
            return;
        }

        // The log file goes first: left alone by a crash, it would be replayed into the next new database.
        var log = path + ".wal";
        if (!File.Exists(log) && !File.Exists(path))
            return;

        logger.LogInformation(
            "{Host}: wipe-on-start, deleting the previous write DB at {WriteDb} so this " +
            "start is a cold start (residency re-evaluates; the published set is the seed). {Reason}",
            host, path, settings.WipeOnStart.Reason);
        File.Delete(log);
        File.Delete(path);
    }

    /// <summary>
    /// Makes the loop without the scoped publishes that the engine refuses. One is an addition for one reader, so a mistake in
    /// it must not stop the rest. The engine refuses the whole list for one mistake, so after a refusal each is tried alone.
    /// </summary>
    internal static (TLoop Loop, IReadOnlyList<SnapshotScopedPublish> Made) MakeLoop<TLoop>(
        IReadOnlyList<SnapshotScopedPublish> scopedPublishes, Func<IReadOnlyList<SnapshotScopedPublish>, TLoop> make,
        Action<SnapshotScopedPublish, SnapshotScopedPublishConfigurationException> refused) where TLoop : IDisposable
    {
        try
        {
            return (make(scopedPublishes), scopedPublishes);
        }
        catch (SnapshotScopedPublishConfigurationException)
        {
            // Reported below, one by one.
        }

        var made = new List<SnapshotScopedPublish>();
        foreach (var scoped in scopedPublishes)
        {
            try
            {
                make([.. made, scoped]).Dispose();
                made.Add(scoped);
            }
            catch (SnapshotScopedPublishConfigurationException exception)
            {
                refused(scoped, exception);
            }
        }

        return (make(made), made);
    }

    // The names of the sources are in the line, not only their number: a mistyped name in a list of sources shows nowhere else.
    private void LogStart(HawtaHostPlan plan, IReadOnlyList<SnapshotScopedPublish> scopedPublishes, string bootId)
    {
        var settings = plan.Settings;
        var sources = plan.Estate.Registry.Sources;
        if (scopedPublishes.Count > 0)
            logger.LogInformation(
                "{Host} scoped publishes: {Scoped}.", host,
                string.Join("; ", scopedPublishes.Select(scoped =>
                    $"'{scoped.SnapshotName}' at {scoped.PublishDirectory} with {string.Join(", ", scoped.Tables)}")));

        var pumping = string.Join(", ", plan.Pumping.Select(source => source.Key));
        logger.LogInformation(
            "{Host} starting: {Sources} sources ({Enabled} enabled: {EnabledKeys}; pumping: {PumpKeys}), " +
            "write DB {WriteDb}, publish {Publish}, duckdb extensions {ExtensionDirectory}, " +
            "mode {Mode}, gate {Gate}, pump batch {BatchSize}, max in-flight rows {MaxInFlightRows}, " +
            "max batches/cycle {MaxPumpBatchesPerCycle}, ingest fan-out {IngestFanOut}, run log {RunLog}.",
            host,
            sources.Count,
            sources.Count(source => source.Enabled),
            string.Join(", ", sources.Where(source => source.Enabled).Select(source => source.Key).Order()),
            pumping.Length > 0 ? pumping : "(none)",
            settings.WriteDatabasePath,
            settings.PublishDirectory,
            settings.ExtensionDirectory ?? "(DuckDB default)",
            settings.DryRun ? "DRY-RUN (dark launch)" : "WET",
            DescribeGate(settings),
            settings.BatchSize,
            settings.MaxInFlightRows,
            settings.MaxPumpBatchesPerCycle,
            settings.IngestDegree == 1
                ? "OFF (degree 1, fetching one source at a time)"
                : $"degree {settings.IngestDegree}, ≤{settings.IngestMaxPerConcurrencyGroup}/remote box, " +
                  $"≤{settings.IngestMaxBufferedRows} buffered rows",
            // The boot id is the name of the run log's files, so the log and the files can be matched.
            settings.RunLog is not { } runLog
                ? $"OFF ({host}:RunLog:Enabled is false)"
                : $"{runLog.Store.Root} every {runLog.Cadence.TotalMinutes:0} min, boot {bootId}" +
                  (PublishPath.IsRemote(runLog.Store.Root) ? " (the container must already exist; the agent never creates one)" : ""));
    }

    private static string DescribeGate(HawtaHostSettings settings)
    {
        if (settings.WriteGate is not { } gate)
            return "UNGATED (dev)";

        return $"blob lease on '{gate.GateName}' in container '{gate.ContainerName}' " +
               "(the container must already exist; the agent never creates one), " +
               (gate.MaxSelfRecoveriesInARow == 0
                   ? "taking back its own gate OFF"
                   : $"taking back its own gate at most {gate.MaxSelfRecoveriesInARow} times in a row") +
               (gate.TakeOverAfter is { } takeOver
                   ? $", taking over after a silent end once the marker has not changed for {takeOver.TotalMinutes:0} min " +
                     $"(not at silent end number {gate.MaxSilentEndsIn24Hours} within 24 hours)"
                   : ", taking over OFF (after a silent end a person resets the gate)") +
               (settings.KeepGate ? ", kept until the process ends (the loop does the cleanup)" : "");
    }

    public override void Dispose()
    {
        // A loop that still works after the shutdown time ran out keeps its database: closing it under the work would crash
        // the native library, and the process ends anyway.
        if (ExecuteTask is null or { IsCompleted: true })
            loop?.Dispose();

        base.Dispose();
    }
}
