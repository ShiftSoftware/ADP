using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using DuckDB.NET.Data;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace ShiftSoftware.ADP.Hawta.Hosting.Tests;

/// <summary>Hosts that run for real, in folders, through <c>AddHawtaHost</c>.</summary>
public sealed class HostTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("hawta-host-").FullName;
    private readonly Lines log = new();

    public void Dispose()
    {
        try { Directory.Delete(root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    // ---- Estates

    private static SourceRegistry OneSource(string tableName, params string[] codes)
    {
        var table = new SnapshotTableDefinition(tableName, [new SnapshotColumn("Code", "VARCHAR")]);
        var key = tableName.ToLowerInvariant();
        return new SourceRegistry([new SnapshotSource
        {
            Key = key,
            RecordIdentity = SourceRecordIdentityDescriptor.LogicalKey("Code"),
            Table = table,
            Cadence = TimeSpan.FromMinutes(5),
            Ingest = context =>
            {
                var staging = context.Store.CreateStagingTable(table);
                using var insert = context.Store.Connection.CreateCommand();
                insert.CommandText =
                    $"""
                    INSERT INTO {staging.QualifiedName} ("Code", "_PrimaryKey", "_RowHash", "_SourceModified")
                    SELECT "Code", "Code", {RowHash.Expression(["Code"])}, NULL
                    FROM (VALUES {string.Join(", ", codes.Select(code => $"('{code}')"))}) AS rows("Code")
                    """;
                insert.ExecuteNonQuery();

                return SnapshotMerge.Execute(context.Store, table, staging, new SnapshotMergeOptions { Source = key, DeletesEnabled = true });
            },
        }]);
    }

    private class Estate : IHawtaEstate
    {
        protected virtual string Table => "First";

        public virtual HawtaEstate Build(HawtaEstateContext context) => new() { Registry = OneSource(Table, "A", "B"), Cosmos = null };

        public void OnStarting(HawtaEstate estate, HawtaEstateContext context) =>
            context.Logger.LogInformation("Own start-up line of {Table}", Table);
    }

    private sealed class SecondEstate : Estate
    {
        protected override string Table => "Second";
    }

    // ---- A host in an app

    [Fact]
    public async Task AHost_ReadsAndPublishes_AndStopsWhenTheAppBeginsToStop()
    {
        using var app = App(services => services.AddHawtaHost<Estate>(Names("First")), Settings("First"));
        await app.StartAsync(TestContext.Current.CancellationToken);
        await Published("First");

        // Not StopAsync, which also cancels the services: only the first sign that the app stops.
        app.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
        var service = Assert.Single(Hosts(app));
        await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        Assert.True(service.ExecuteTask.IsCompletedSuccessfully);
        Assert.Contains(log.Written, line => line.Message.StartsWith("First starting: 1 sources (1 enabled: first; pumping: (none))", StringComparison.Ordinal));
        Assert.Contains(log.Written, line => line.Message == "Own start-up line of First");
        Assert.DoesNotContain(log.Written, line => line.Level >= LogLevel.Error);
        await app.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task TwoHosts_RunSideBySide()
    {
        using var app = App(
            services => services.AddHawtaHost<Estate>(Names("First")).AddHawtaHost<SecondEstate>(Names("Second")),
            Settings("First"), Settings("Second"));

        await app.StartAsync(TestContext.Current.CancellationToken);
        await Task.WhenAll(Published("First"), Published("Second"));
        await app.StopAsync(TestContext.Current.CancellationToken);

        Assert.DoesNotContain(log.Written, line => line.Level >= LogLevel.Error);
        Assert.True(File.Exists(Path.Combine(root, "First.duckdb")) && File.Exists(Path.Combine(root, "Second.duckdb")));
    }

    [Theory]
    [InlineData("Same", "BCleanup", "b", "b.duckdb")]
    [InlineData("B", "SameCleanup", "b", "b.duckdb")]
    [InlineData("B", "BCleanup", "Same-set", "b.duckdb")]
    [InlineData("B", "BCleanup", "b", "same.duckdb")]
    public void TwoHosts_CannotShareAName(string section, string cleanup, string snapshot, string file)
    {
        static HawtaHostOptions Options(string section, string cleanup, string snapshot, string file) =>
            new() { Section = section, CleanupSection = cleanup, DefaultSnapshotName = snapshot, DefaultWriteDatabaseFile = file };
        var services = new ServiceCollection().AddHawtaHost<Estate>(Options("same", "samecleanup", "same-set", "SAME.duckdb"));

        Assert.Throws<InvalidOperationException>(() => services.AddHawtaHost<SecondEstate>(Options(section, cleanup, snapshot, file)));
    }

    [Fact]
    public async Task TwoHostsWithTheSameWriteDatabaseInTheirSettings_OnlyOneRuns_AndItsDatabaseStays()
    {
        var second = Settings("Second");
        second["Second:WriteDatabasePath"] = Path.Combine(root, "other", "..", "First.duckdb");
        second["Second:WipeOnStart"] = "true";
        var first = Settings("First");
        first["First:WipeOnStart"] = "true";
        using var app = App(services => services.AddHawtaHost<Estate>(Names("First")).AddHawtaHost<SecondEstate>(Names("Second")), first, second);

        await app.StartAsync(TestContext.Current.CancellationToken);
        var until = DateTime.UtcNow.AddSeconds(30);
        while (Hosts(app).All(host => host.ExecuteTask is not { IsCompleted: true }) && DateTime.UtcNow < until)
            await Task.Delay(50, TestContext.Current.CancellationToken);

        Assert.Single(Hosts(app), host => host.ExecuteTask is { IsCompleted: true });
        Assert.Single(log.Written, line => line.Level >= LogLevel.Error);
        Assert.DoesNotContain(log.Written, line => line.Message.Contains("deleting the previous write DB", StringComparison.Ordinal));
        await app.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public void ARefusedPlace_IsNamedWithoutItsConnectionString()
    {
        const string secret = "UseDevelopmentStorage=true";
        HawtaHostSettings Read(string name)
        {
            var settings = Settings(name);
            settings[$"{name}:GateConnectionString"] = secret;
            settings[$"{name}:SnapshotName"] = "shared";
            return Plan(settings, () => new Estate(), section: name)!.Settings;
        }

        var places = new HawtaPlacesInUse();
        places.Take("First", Read("First"));
        var refused = Assert.Throws<InvalidOperationException>(() => places.Take("Second", Read("Second")));

        Assert.StartsWith("Second and First have the same write gate (hawta-write-gate/shared), so Second stays off.", refused.Message);
        Assert.DoesNotContain(secret, refused.Message);

        // The same folder, written in another way.
        var same = Settings("Third");
        same["Third:PublishDirectory"] = Path.Combine(root, "x", "..", "First-published") + Path.DirectorySeparatorChar;
        same["Third:SnapshotName"] = "shared";
        refused = Assert.Throws<InvalidOperationException>(() => places.Take("Third", Plan(same, () => new Estate(), section: "Third")!.Settings));
        Assert.Contains("the same published set", refused.Message);
    }

    /// <summary>
    /// With a real gate blob in the storage emulator. The second app must not wait: a gate that was not handed back is taken
    /// over only after five minutes.
    /// </summary>
    [Fact]
    public async Task WhenTheAppStops_TheGateIsHandedBack_AndTheNextAppStartsAtOnce()
    {
        const string storage = "UseDevelopmentStorage=true";
        Assert.SkipUnless(await EmulatorAnswersAsync(), "The storage emulator (Azurite) does not run on this machine.");
        var gates = new BlobContainerClient(storage, "hawta-write-gate");
        await gates.CreateIfNotExistsAsync(cancellationToken: TestContext.Current.CancellationToken);
        var name = $"hosting-test-{Guid.NewGuid():N}";
        try
        {
            for (var start = 1; start <= 2; start++)
            {
                var settings = Settings("First");
                settings.Remove("First:AllowUngated");
                settings["First:GateConnectionString"] = storage;
                settings["First:KeepGate"] = "true";
                settings["First:SnapshotName"] = name;
                settings["First:PublishDirectory"] = Path.Combine(root, $"start-{start}", "First-published");
                settings["First:WriteDatabasePath"] = Path.Combine(root, $"start-{start}", "First.duckdb");
                using var app = App(services => services.AddHawtaHost<Estate>(Names("First")), settings);

                await app.StartAsync(TestContext.Current.CancellationToken);
                await Published("First", Path.Combine($"start-{start}", "First-published"), name);
                await app.StopAsync(TestContext.Current.CancellationToken);
            }

            // Only a holder that handed the gate back leaves this state, and a lease that nobody holds.
            var marker = Assert.Single(gates.GetBlobs(BlobTraits.None, BlobStates.None, name, TestContext.Current.CancellationToken).ToList());
            Assert.Equal(LeaseState.Available, marker.Properties.LeaseState);
            Assert.DoesNotContain(log.Written, line => line.Level >= LogLevel.Error);
        }
        finally
        {
            await gates.DeleteBlobIfExistsAsync(name, cancellationToken: CancellationToken.None);
        }
    }

    private static async Task<bool> EmulatorAnswersAsync()
    {
        using var client = new TcpClient();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await client.ConnectAsync(IPAddress.Loopback, 10000, limit.Token);
            return true;
        }
        catch (Exception exception) when (exception is SocketException or OperationCanceledException)
        {
            return false;
        }
    }

    private sealed class Watching : Estate, IHawtaEstate
    {
        public TaskCompletionSource Prepared { get; } = new();
        public ConcurrentQueue<SnapshotAgentEvent> Events { get; } = new();

        public override HawtaEstate Build(HawtaEstateContext context) => new()
        {
            Registry = new SourceRegistry([.. OneSource(Table, "A").Sources, new SnapshotSource
            {
                Key = "wrong",
                RecordIdentity = SourceRecordIdentityDescriptor.LogicalKey("Code"),
                Table = new SnapshotTableDefinition("Wrong", [new SnapshotColumn("Code", "VARCHAR")]),
                Cadence = TimeSpan.FromMinutes(5),
                Ingest = _ => throw new InvalidOperationException("The row of a customer"),
            }]),
            Cosmos = null,
        };

        public Task PrepareAsync(HawtaEstate estate, HawtaEstateContext context, CancellationToken cancellationToken) =>
            Prepared.Task.WaitAsync(cancellationToken);

        public void OnEvent(SnapshotAgentEvent agentEvent)
        {
            Events.Enqueue(agentEvent);
            throw new InvalidOperationException("OnEvent failed");
        }
    }

    /// <summary>What an app of its own needs: a wait before the first cycle, the loop's events, and no row of a source in the log.</summary>
    [Fact]
    public async Task TheEstate_PreparesFirst_SeesEveryEvent_AndTheLogHasOnlyItsOwnTextOfAnError()
    {
        var estate = new Watching();
        var names = new HawtaHostOptions
        {
            Section = "First", CleanupSection = "FirstCleanup", DefaultSnapshotName = "first", DefaultWriteDatabaseFile = "First.duckdb",
            DescribeException = exception => $"<{exception.GetType().Name}>",
        };
        using var app = App(services => services.AddSingleton(estate).AddHawtaHost<Delegating>(names), Settings("First"));
        var status = app.Services.GetRequiredService<HawtaHostStatus>();
        Assert.Equal(("First", HawtaHostState.NotStarted), (status.Section, status.State));

        await app.StartAsync(TestContext.Current.CancellationToken);
        await Task.Delay(300, TestContext.Current.CancellationToken);
        Assert.Equal(HawtaHostState.Starting, status.State);
        Assert.False(File.Exists(Path.Combine(root, "First.duckdb")));

        estate.Prepared.SetResult();
        await Until(() => estate.Events.Any(entry => entry.SourceKey == "wrong") && log.Written.Any(line => line.Message.Contains("OnEvent failed", StringComparison.Ordinal)));
        Assert.Equal(HawtaHostState.Running, status.State);
        await app.StopAsync(TestContext.Current.CancellationToken);

        Assert.Equal((HawtaHostState.Stopped, null), (status.State, status.Failure));
        Assert.Contains(log.Written, line => line.Message.StartsWith("First [wrong]: ", StringComparison.Ordinal) && line.Message.EndsWith(" <InvalidOperationException>", StringComparison.Ordinal));
        Assert.DoesNotContain(log.Written, line => line.Message.Contains("The row of a customer", StringComparison.Ordinal));
        Assert.Equal(0, log.Exceptions);
    }

    private sealed class Delegating(Watching estate) : IHawtaEstate
    {
        public HawtaEstate Build(HawtaEstateContext context) => estate.Build(context);
        public Task PrepareAsync(HawtaEstate made, HawtaEstateContext context, CancellationToken cancellationToken) => estate.PrepareAsync(made, context, cancellationToken);
        public void OnEvent(SnapshotAgentEvent agentEvent) => estate.OnEvent(agentEvent);
    }

    private sealed class StoppedInPrepare : Estate, IHawtaEstate
    {
        public static readonly TaskCompletionSource Waits = new();

        // A database client can answer a stop with an exception type of its own.
        public async Task PrepareAsync(HawtaEstate estate, HawtaEstateContext context, CancellationToken cancellationToken)
        {
            Waits.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, cancellationToken); }
            catch (OperationCanceledException) { throw new InvalidOperationException("The command was cancelled."); }
        }
    }

    [Fact]
    public async Task AStopWhileTheEstatePrepares_IsNoError_AndNothingStarts()
    {
        using var app = App(services => services.AddHawtaHost<StoppedInPrepare>(Names("First")), Settings("First"));
        await app.StartAsync(TestContext.Current.CancellationToken);
        await StoppedInPrepare.Waits.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        await app.StopAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HawtaHostState.Stopped, app.Services.GetRequiredService<HawtaHostStatus>().State);
        Assert.DoesNotContain(log.Written, line => line.Level >= LogLevel.Error);
        Assert.False(File.Exists(Path.Combine(root, "First.duckdb")));
    }

    private sealed class PreparesAtTheThirdTry : Estate, IHawtaEstate
    {
        public static int Tries;
        public static readonly TaskCompletionSource ThirdTry = new();

        public async Task PrepareAsync(HawtaEstate estate, HawtaEstateContext context, CancellationToken cancellationToken)
        {
            // Also a time limit of the estate's own is only a failed try, and not a stop of the app.
            if (++Tries < 3)
                throw Tries == 1 ? new InvalidOperationException("The account does not answer.") : new OperationCanceledException("The time is over.");
            await ThirdTry.Task.WaitAsync(cancellationToken);
        }
    }

    [Fact]
    public async Task AnEstateThatCannotPrepareYet_IsAskedAgain_AndTheStatusSaysWhyItWaits()
    {
        var settings = Settings("First");
        settings["First:WipeOnStart"] = "true";
        using var app = App(services => services.AddHawtaHost<PreparesAtTheThirdTry>(Names("First")), settings);
        var status = app.Services.GetRequiredService<HawtaHostStatus>();
        Assert.Single(Hosts(app)).RetryAfter = TimeSpan.FromMilliseconds(50);
        File.WriteAllText(Path.Combine(root, "First.duckdb.wal"), "of the last run");

        await app.StartAsync(TestContext.Current.CancellationToken);
        await Until(() => PreparesAtTheThirdTry.Tries == 3);

        Assert.Equal((HawtaHostState.Starting, "The time is over."), (status.State, status.Failure?.Message));
        Assert.Equal((null, false), (status.BootStartedAt, status.HasCompletedAServiceableCycle));
        bool Wiped() => log.Written.Any(line => line.Message.Contains("deleting the previous write DB", StringComparison.Ordinal));
        Assert.Equal((false, "of the last run"), (Wiped(), File.ReadAllText(Path.Combine(root, "First.duckdb.wal"))));
        Assert.Equal(2, log.Written.Count(line => line.Level == LogLevel.Error));
        Assert.All(log.Written.Where(line => line.Level == LogLevel.Error),
            line => Assert.StartsWith("First: the estate could not prepare itself", line.Message, StringComparison.Ordinal));

        PreparesAtTheThirdTry.ThirdTry.SetResult();
        await Until(() => status.HasCompletedAServiceableCycle);
        Assert.Equal((HawtaHostState.Running, null, true), (status.State, status.Failure, Wiped()));
        Assert.InRange(status.BootStartedAt!.Value, DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow);
        await app.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task APublishPlaceThatDoesNotAnswer_IsTriedAgain_AndAStopDoesNotWaitForTheNextTry()
    {
        // A file in the place of the folder.
        var place = Path.Combine(root, "First-published");
        File.WriteAllText(place, "");
        async Task<HawtaHostStatus> Start(IHost app)
        {
            var status = app.Services.GetRequiredService<HawtaHostStatus>();
            await app.StartAsync(TestContext.Current.CancellationToken);
            await Until(() => status.Failure is not null);
            Assert.Equal(HawtaHostState.Starting, status.State);
            return status;
        }

        using (var stopped = App(services => services.AddHawtaHost<Estate>(Names("First")), Settings("First")))
        {
            var status = await Start(stopped);
            await stopped.StopAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            Assert.Equal((HawtaHostState.Stopped, null), (status.State, status.Failure));
        }

        using var app = App(services => services.AddHawtaHost<Estate>(Names("First")), Settings("First"));
        Assert.Single(Hosts(app)).RetryAfter = TimeSpan.FromMilliseconds(50);
        await Start(app);
        File.Delete(place);
        await Published("First");
        Assert.DoesNotContain(log.Written, line => line.Level >= LogLevel.Error);
        await app.StopAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>The app's own text of an error cannot be made: the line is still written, and the app goes on.</summary>
    [Fact]
    public async Task ATextOfAnErrorThatFails_LosesNoLine_AndDoesNotStopTheApp()
    {
        var names = new HawtaHostOptions
        {
            Section = "First", CleanupSection = "FirstCleanup", DefaultSnapshotName = "first", DefaultWriteDatabaseFile = "First.duckdb",
            DescribeException = exception => exception.InnerException!.Message,
        };
        using var app = App(services => services.AddHawtaHost<FailingStart>(names), Settings("First"));
        await app.StartAsync(TestContext.Current.CancellationToken);
        await Task.WhenAll(Hosts(app).Select(service => service.ExecuteTask!)).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        Assert.False(app.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.IsCancellationRequested);
        var error = Assert.Single(log.Written, line => line.Level == LogLevel.Error);
        Assert.StartsWith("First failed to start and is staying DARK", error.Message, StringComparison.Ordinal);
        Assert.EndsWith("InvalidOperationException (its text could not be made: NullReferenceException)", error.Message, StringComparison.Ordinal);
        await app.StopAsync(TestContext.Current.CancellationToken);
    }

    private sealed class FailingStart : Estate, IHawtaEstate
    {
        void IHawtaEstate.OnStarting(HawtaEstate estate, HawtaEstateContext context) => throw new InvalidOperationException("The row of a customer");
    }

    /// <summary>Nothing is read by then, and the text says which setting is wrong. Later errors get the app's own text.</summary>
    [Fact]
    public async Task AnErrorBeforeAnythingIsRead_KeepsItsText()
    {
        HawtaHostOptions Described(string name) => new()
        {
            Section = name, CleanupSection = name + "Cleanup", DefaultSnapshotName = name, DefaultWriteDatabaseFile = name + ".duckdb",
            DescribeException = _ => "<hidden>",
        };
        var wrong = Settings("WrongSetting");
        wrong["WrongSetting:IngestDegree"] = "0";
        // A file in the place of the folder.
        File.WriteAllText(Path.Combine(root, "file"), "");
        var wrongPath = Settings("WrongPath");
        wrongPath["WrongPath:WriteDatabasePath"] = Path.Combine(root, "file", "x.duckdb");
        using var app = App(
            services => services.AddHawtaHost<Estate>(Described("WrongSetting")).AddHawtaHost<FailingBuild>(Described("FailingBuild"))
                .AddHawtaHost<FailingConstructor>(Described("FailingConstructor")).AddHawtaHost<Estate>(Described("WrongPath"))
                .AddHawtaHost<FailingStart>(Described("FailingStart")),
            wrong, wrongPath, Settings("FailingBuild"), Settings("FailingConstructor"), Settings("FailingStart"));
        await app.StartAsync(TestContext.Current.CancellationToken);
        await Task.WhenAll(Hosts(app).Select(service => service.ExecuteTask!)).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        Assert.Equal(4, log.Exceptions);
        Assert.Contains("The estate failed.", log.Texts);
        Assert.Contains("The estate's constructor failed.", log.Texts);
        Assert.Contains(log.Texts, text => text.StartsWith("WrongSetting:IngestDegree", StringComparison.Ordinal));
        Assert.Contains(log.Texts, text => text.Contains(Path.Combine(root, "file"), StringComparison.Ordinal));
        Assert.EndsWith(" <hidden>", Assert.Single(log.Written, line => line.Level == LogLevel.Error && line.Message.StartsWith("FailingStart ", StringComparison.Ordinal)).Message);
        await app.StopAsync(TestContext.Current.CancellationToken);
    }

    private static async Task Until(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(30);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < until, "It did not happen within 30 seconds.");
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
    }

    private sealed class FailingConstructor : IHawtaEstate
    {
        public FailingConstructor() => throw new InvalidOperationException("The estate's constructor failed.");
        public HawtaEstate Build(HawtaEstateContext context) => throw new NotSupportedException();
    }

    private sealed class FailingBuild : IHawtaEstate
    {
        public HawtaEstate Build(HawtaEstateContext context) => throw new InvalidOperationException("The estate failed.");
    }

    [Fact]
    public async Task AHostThatCannotStart_StaysOff_AndTheAppGoesOn()
    {
        var wrong = Settings("WrongSetting");
        wrong["WrongSetting:IngestDegree"] = "0";
        var ungated = Settings("Ungated");
        ungated["Ungated:AllowUngated"] = "false";
        using var app = App(
            services => services
                .AddHawtaHost<Estate>(Names("WrongSetting"))
                .AddHawtaHost<Estate>(Names("Ungated"))
                .AddHawtaHost<FailingConstructor>(Names("FailingConstructor"))
                .AddHawtaHost<FailingBuild>(Names("FailingBuild"))
                .AddHawtaHost<Estate>(Names("SwitchedOff")),
            wrong, ungated, Settings("FailingConstructor"), Settings("FailingBuild"));

        await app.StartAsync(TestContext.Current.CancellationToken);
        await Task.WhenAll(Hosts(app).Select(service => service.ExecuteTask!))
            .WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        Assert.False(app.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.IsCancellationRequested);
        var errors = log.Written.Where(line => line.Level == LogLevel.Error).Select(line => line.Message).ToList();
        Assert.Equal(4, errors.Count);
        Assert.Contains(errors, message => message.StartsWith("Ungated:Enabled is set but no GateConnectionString", StringComparison.Ordinal));
        foreach (var host in new[] { "WrongSetting", "FailingConstructor", "FailingBuild" })
            Assert.Contains(errors, message => message.StartsWith($"{host} failed to start and is staying DARK", StringComparison.Ordinal));
        Assert.Contains(log.Written, line => line.Message.StartsWith("SwitchedOff is disabled", StringComparison.Ordinal));
        Assert.Empty(Directory.GetFiles(root, "*.duckdb"));

        var states = app.Services.GetServices<HawtaHostStatus>().ToDictionary(status => status.Section);
        Assert.Equal((HawtaHostState.Off, null), (states["SwitchedOff"].State, states["SwitchedOff"].Failure));
        Assert.All(new[] { "Ungated", "WrongSetting", "FailingConstructor", "FailingBuild" }, name => Assert.Equal(HawtaHostState.Failed, states[name].State));
        Assert.Equal("The estate failed.", states["FailingBuild"].Failure!.Message);
        Assert.StartsWith("Ungated has no write gate", states["Ungated"].Failure!.Message, StringComparison.Ordinal);
        await app.StopAsync(TestContext.Current.CancellationToken);
    }

    private sealed class ScopedEstate : Estate
    {
        public override HawtaEstate Build(HawtaEstateContext context)
        {
            SnapshotScopedPublish Set(string name, string table) => new()
            {
                SnapshotName = name, PublishDirectory = context.Settings.PublishDirectory + "-" + name, Tables = [table],
            };
            return new()
            {
                Registry = OneSource("First", "A"), Cosmos = null, ScopedPublishes = [Set("wrong", "NoSuchTable"), Set("right", "First")],
            };
        }
    }

    [Fact]
    public async Task AScopedPublishThatTheEngineRefuses_IsLeftOut_AndTheRestRuns()
    {
        using var app = App(services => services.AddHawtaHost<ScopedEstate>(Names("First")), Settings("First"));
        await app.StartAsync(TestContext.Current.CancellationToken);
        await Published("First");
        await app.StopAsync(TestContext.Current.CancellationToken);

        var error = Assert.Single(log.Written, line => line.Level == LogLevel.Error);
        Assert.StartsWith("First: the scoped publish 'wrong' is misconfigured and is switched OFF for this run.", error.Message);
        Assert.Contains(log.Written, line => line.Message.StartsWith("First scoped publishes: 'right' at ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("true")]
    [InlineData(null)]
    public async Task TheWriteDatabaseOfTheLastRun_IsDeletedOnlyWithWipeOnStart(string? wipeOnStart)
    {
        long TablesOfTheLastRun(string sql)
        {
            using var connection = new DuckDBConnection($"DataSource={Path.Combine(root, "First.duckdb")}");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = sql + "SELECT count(*) FROM duckdb_tables() WHERE table_name = 'of_the_last_run'";
            return Convert.ToInt64(command.ExecuteScalar());
        }

        TablesOfTheLastRun("CREATE TABLE of_the_last_run (id INTEGER); ");
        Assert.Equal(1, TablesOfTheLastRun(""));
        var settings = Settings("First");
        settings["First:WipeOnStart"] = wipeOnStart;
        using (var app = App(services => services.AddHawtaHost<Estate>(Names("First")), settings))
        {
            await app.StartAsync(TestContext.Current.CancellationToken);
            await Published("First");
            await app.StopAsync(TestContext.Current.CancellationToken);
        }

        Assert.Equal(wipeOnStart is null ? 1 : 0, TablesOfTheLastRun(""));
        Assert.Equal(wipeOnStart is null, log.Written.Any(line =>
            line.Level == LogLevel.Warning && line.Message.StartsWith("First: NOT wiping", StringComparison.Ordinal)));
    }

    // ---- The plan

    /// <summary>For an app that holds clients of two accounts, as one does while it moves from one to the other.</summary>
    private sealed class TwoAccounts([FromKeyedServices("new")] CosmosClient target) : IHawtaEstate
    {
        public HawtaEstate Build(HawtaEstateContext context) => new()
        {
            Registry = OneSource("First", "A"),
            Cosmos = target,
            ConfigureConnection = connection =>
            {
                using var command = connection.CreateCommand();
                command.CommandText = "CREATE TEMP TABLE limit_when_the_estate_was_asked AS SELECT current_setting('memory_limit') AS value";
                command.ExecuteNonQuery();
            },
        };
    }

    private static ServiceProvider BothAccounts()
    {
        return new ServiceCollection()
            .AddSingleton(_ => Client("old"))
            .AddKeyedSingleton("new", (_, _) => Client("new"))
            .BuildServiceProvider();

        static CosmosClient Client(string name) => new($"https://{name}.made-up.invalid", Convert.ToBase64String("made-up"u8.ToArray()));
    }

    [Fact]
    public void TheLoopGetsTheAccountThatTheEstateNames()
    {
        using var services = BothAccounts();

        var plan = Plan(Settings("First"), () => ActivatorUtilities.CreateInstance<TwoAccounts>(services), services)!;

        Assert.Equal(new Uri("https://new.made-up.invalid/"), plan.Estate.Cosmos!.Endpoint);
    }

    [Fact]
    public void TheMemoryLimit_IsSetBeforeTheEstatesOwnFunctions()
    {
        using var services = BothAccounts();
        var settings = Settings("First");
        settings["First:DuckDbMemoryLimit"] = "512MiB";
        var plan = Plan(settings, () => ActivatorUtilities.CreateInstance<TwoAccounts>(services), services)!;
        using var connection = new DuckDBConnection("DataSource=:memory:");
        connection.Open();

        plan.Options.ConfigureStoreConnection!(connection);

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM limit_when_the_estate_was_asked";
        Assert.Equal("512.0 MiB", command.ExecuteScalar());
    }

    private sealed class Nowhere : IReplicationDestination
    {
        public string Name => "Nowhere";
        public ValueTask<IReadOnlyList<ReplicationPlan>> PlanAsync(IReadOnlyList<DirtyRow> rows, ReplicationPlanContext context, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ReplicationSendResult> SendAsync(DirtyRow row, ReplicationPlan plan, ReplicationSendContext context, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    /// <summary>
    /// Two sources that send to Cosmos, one with limits of its own for its own destination, and one that sends nothing. The first
    /// two take their limits from the settings only when it "copies".
    /// </summary>
    private sealed class Sending(bool copies) : IHawtaEstate
    {
        public HawtaEstate Build(HawtaEstateContext context)
        {
            SnapshotSource Source(string name, IReplicationDestination? own = null)
            {
                var from = OneSource(name, "A").Sources[0];
                var limits = own is null && copies ? context.Settings.PumpLimitsFor(from.Key, from.Table) : null;
                return new SnapshotSource
                {
                    Key = from.Key, RecordIdentity = from.RecordIdentity, Table = from.Table, Cadence = from.Cadence, Ingest = from.Ingest,
                    Destination = own, Families = own is null ? [new CosmosFamilyMapping { Family = name, Database = "Data", Container = name, Map = _ => throw new NotSupportedException() }] : null,
                    ReplicationBatchSize = limits?.BatchSize ?? (own is null ? 1000 : 7), ReplicationMaxInFlightRows = limits?.MaxInFlightRows ?? 1,
                    ReplicationTimeLimit = limits?.TimeLimit,
                };
            }

            return new() { Registry = new SourceRegistry([Source("Second"), Source("First"), Source("Own", new Nowhere()), .. OneSource("Third", "A").Sources]), Cosmos = null };
        }
    }

    [Fact]
    public void ASourceWithOtherLimitsThanTheSettings_IsNamedInAWarning()
    {
        List<string> Warnings(bool copies, params (string Key, string Value)[] values)
        {
            log.Written.Clear();
            var settings = Settings("First");
            foreach (var (key, value) in values)
                settings[key] = value;
            var plan = Plan(settings, () => new Sending(copies))!;
            if (copies)
                Assert.Equal((20, 4, TimeSpan.FromSeconds(9)), Limits(plan, "second"));
            return [.. log.Written.Where(line => line.Level == LogLevel.Warning && line.Message.Contains("PumpOverrides", StringComparison.Ordinal)).Select(line => line.Message)];
        }

        static (int, int, TimeSpan?) Limits(HawtaHostPlan plan, string key)
        {
            var source = plan.Estate.Registry.Sources.Single(source => source.Key == key);
            return (source.ReplicationBatchSize, source.ReplicationMaxInFlightRows, source.ReplicationTimeLimit);
        }

        var loop = ("First:MaxInFlightRows", "4");
        var own = new[] { ("First:PumpOverrides:SECOND:BatchSize", "20"), ("First:PumpOverrides:SECOND:TimeLimitSeconds", "9") };

        Assert.Empty(Warnings(copies: true, [loop, .. own]));
        Assert.Empty(Warnings(copies: false));
        Assert.EndsWith(" in the settings: first, second.", Assert.Single(Warnings(copies: false, [loop, .. own])));
        Assert.EndsWith(" in the settings: second.", Assert.Single(Warnings(copies: false, own)));

        // The engine's own defaults (1000 and 1) are the limits of another key: still not copied.
        Assert.EndsWith(" in the settings: first, second.",
            Assert.Single(Warnings(copies: false, [("First:MaxInFlightRows", "50"), ("First:PumpOverrides:third:MaxInFlightRows", "1")])));

        // The key of a source that has its own limits, and a mistyped key.
        Assert.Collection(Warnings(copies: true, [loop, .. own, ("First:PumpOverrides:own:BatchSize", "40"), ("First:PumpOverrides:secnd:BatchSize", "20")]),
            line => Assert.EndsWith(" in the settings: own.", line, StringComparison.Ordinal),
            line => Assert.EndsWith(" keys that are no source and no table: secnd.", line, StringComparison.Ordinal));
    }

    [Fact]
    public void ATableNameInPumpOverrides_CountsForItsSources_AndASourcesOwnKeyWins()
    {
        var settings = Settings("First");
        foreach (var (key, value) in new[] { ("Stock:BatchSize", "20"), ("Stock:MaxInFlightRows", "4"), ("stock/a:BatchSize", "30") })
            settings["First:PumpOverrides:" + key] = value;
        var read = Plan(settings, () => new Estate())!.Settings;
        var table = new SnapshotTableDefinition("STOCK", [new SnapshotColumn("Code", "VARCHAR")]);

        (int, int, TimeSpan?) Limits(string key) => read.PumpLimitsFor(key, table) is var limits ? (limits.BatchSize, limits.MaxInFlightRows, limits.TimeLimit) : default;
        Assert.Equal((30, 4, null), Limits("stock/a"));
        Assert.Equal((20, 4, null), Limits("stock/b"));
        Assert.Contains(log.Written, line => line.Message.EndsWith(" keys that are no source and no table: Stock, stock/a.", StringComparison.Ordinal));

        // In an estate with that table, the key is known, also when no source has it.
        log.Written.Clear();
        var plan = Plan(settings, () => new StockOfTwoShops())!;
        Assert.All(plan.Estate.Registry.Sources, source => Assert.Equal((20, 4), (source.ReplicationBatchSize, source.ReplicationMaxInFlightRows)));
        Assert.EndsWith(" keys that are no source and no table: stock/a.", Assert.Single(log.Written, line => line.Level == LogLevel.Warning && line.Message.Contains("PumpOverrides", StringComparison.Ordinal)).Message);
    }

    private sealed class StockOfTwoShops : IHawtaEstate
    {
        public HawtaEstate Build(HawtaEstateContext context)
        {
            var from = OneSource("Stock", "A").Sources[0];
            CosmosFamilyMapping[] families = [new() { Family = "Stock", Database = "Data", Container = "Stock", Map = _ => throw new NotSupportedException() }];
            return new()
            {
                Cosmos = null,
                Registry = new SourceRegistry(new[] { "shop-1", "shop-2" }.Select(key =>
                {
                    var limits = context.Settings.PumpLimitsFor(key, from.Table);
                    return new SnapshotSource
                    {
                        Key = key, SourceScope = key, RecordIdentity = from.RecordIdentity, Table = from.Table, Cadence = from.Cadence, Ingest = from.Ingest,
                        Families = families, ReplicationBatchSize = limits.BatchSize, ReplicationMaxInFlightRows = limits.MaxInFlightRows, ReplicationTimeLimit = limits.TimeLimit,
                    };
                })),
            };
        }
    }

    [Fact]
    public void ThePlan_TouchesNothing()
    {
        var settings = Settings("First");
        settings["First:WipeOnStart"] = "true";
        File.WriteAllText(Path.Combine(root, "First.duckdb"), "kept");

        Assert.True(Plan(settings, () => new Estate())!.Settings.WipesWriteDatabase);

        Assert.Equal("First.duckdb", Path.GetFileName(Assert.Single(Directory.GetFileSystemEntries(root))));
    }

    [Fact]
    public void KeepGate_NeedsTheTakeOver_AndBringsTheCleanup()
    {
        HawtaHostPlan With(params (string Key, string Value)[] values)
        {
            log.Written.Clear();
            var settings = Settings("First");
            settings["First:GateConnectionString"] = "UseDevelopmentStorage=true";
            settings["First:KeepGate"] = "true";
            foreach (var (key, value) in values)
                settings[key] = value;
            return Plan(settings, () => new Estate())!;
        }

        int Errors() => log.Written.Count(line => line.Level == LogLevel.Error);

        var kept = With(("FirstCleanup:CadenceMinutes", "10"), ("FirstCleanup:MinimumAgeMinutes", "60"));
        Assert.Equal((true, true, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(60), 0),
            (kept.Options.KeepGate, kept.Settings.AllowsReadsBetweenCycles, kept.Options.CleanupCadence, kept.Options.CleanupMinimumAge, Errors()));

        // A wrong cleanup setting must not stop the loop.
        var wrongCleanup = With(("FirstCleanup:MinimumAgeMinutes", "0"));
        Assert.Equal((true, TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(45), 1),
            (wrongCleanup.Options.KeepGate, wrongCleanup.Options.CleanupCadence, wrongCleanup.Options.CleanupMinimumAge, Errors()));

        // Nor must KeepGate without the take-over, on the way back from a step.
        var noTakeOver = With(("First:GateTakeOverAfterMinutes", "0"));
        Assert.Equal((false, false, 1), (noTakeOver.Options.KeepGate, noTakeOver.Settings.AllowsReadsBetweenCycles, Errors()));

        var noGate = With(("First:GateConnectionString", ""));
        Assert.Equal((false, true, 1), (noGate.Options.KeepGate, noGate.Settings.AllowsReadsBetweenCycles, Errors()));
    }

    // ---- Helpers

    private static HawtaHostOptions Names(string name) => new()
    {
        Section = name,
        CleanupSection = name + "Cleanup",
        DefaultSnapshotName = name.ToLowerInvariant(),
        DefaultWriteDatabaseFile = name + ".duckdb",
    };

    private Dictionary<string, string?> Settings(string name) => new()
    {
        [$"{name}:Enabled"] = "true",
        [$"{name}:AllowUngated"] = "true",
        [$"{name}:WriteDatabasePath"] = Path.Combine(root, name + ".duckdb"),
        [$"{name}:PublishDirectory"] = Path.Combine(root, name + "-published"),
    };

    private HawtaHostPlan? Plan(Dictionary<string, string?> settings, Func<IHawtaEstate> estate, IServiceProvider? services = null, string section = "First") =>
        HawtaHostPlan.Build(
            new ConfigurationBuilder().AddInMemoryCollection(settings).Build(), Names(section),
            services ?? new ServiceCollection().BuildServiceProvider(), log, estate, _ => null);

    private IHost App(Action<IServiceCollection> add, params Dictionary<string, string?>[] settings)
    {
        var builder = new HostApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        foreach (var part in settings)
            builder.Configuration.AddInMemoryCollection(part);
        builder.Logging.AddProvider(log);
        add(builder.Services);
        return builder.Build();
    }

    private static List<HawtaHostService> Hosts(IHost app) => [.. app.Services.GetServices<IHostedService>().OfType<HawtaHostService>()];

    private async Task Published(string name, string? folder = null, string? snapshot = null)
    {
        var place = Path.Combine(root, folder ?? name + "-published");
        var until = DateTime.UtcNow.AddSeconds(30);
        PublishedSnapshot? published = null;
        while (!Directory.Exists(place) || (published = PublishedSnapshot.ReadNewest(place, snapshot ?? name.ToLowerInvariant())) is null)
        {
            Assert.True(DateTime.UtcNow < until, "Nothing was published. " + string.Join(" | ", log.Written.Select(line => line.Message)));
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }

        Assert.Equal([name], published.Tables.Select(table => table.Table));
    }

    private sealed class Lines : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<(LogLevel Level, string Message)> Written { get; } = new();
        public ConcurrentQueue<string> Texts { get; } = new();
        public int Exceptions => Texts.Count;

        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Dispose() { }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (exception is not null)
                Texts.Enqueue(exception.Message);
            Written.Enqueue((logLevel, formatter(state, exception)));
        }
    }
}
