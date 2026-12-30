using Xunit;

namespace ShiftSoftware.ADP.Hawta.Tests;

/// <summary>
/// Scoped publishes: a second published set that carries some of the tables, in a place of its own
/// (<see cref="SnapshotScopedPublish"/>). What a reader of that place sees, when its store is touched and when it
/// is not, that it can never fail a cycle, and which configurations the loop refuses.
/// </summary>
public sealed class ScopedPublishTests : IDisposable
{
    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 8, 1, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan by) => now += by;
    }

    /// <summary>A real local store that counts how often it is made ready, and can be made to fail there.</summary>
    private sealed class WatchedStore(PublishStore inner) : PublishStore
    {
        public int TimesMadeReady { get; private set; }
        public bool Down { get; set; }

        /// <summary>The next commit lands, and the caller is told that it did not.</summary>
        public bool CommitLandsButFails { get; set; }

        /// <summary>The next commit lands, and the clean-up after it fails.</summary>
        public bool SweepFails { get; set; }

        /// <summary>The next read of a manifest fails.</summary>
        public bool ReadFails { get; set; }

        public Action? OnReady { get; set; }

        private bool committed;

        public override string Root => inner.Root;

        public override void EnsureReady()
        {
            TimesMadeReady++;
            OnReady?.Invoke();
            if (Down)
                throw new IOException("The scoped place is unreachable (simulated outage).");
            if (SweepFails && committed)
            {
                SweepFails = false;
                throw new IOException("The clean-up failed (simulated).");
            }
            inner.EnsureReady();
        }

        public override IReadOnlyList<PublishEntry> List(string? relativePrefix = null) => inner.List(relativePrefix);
        public override bool Exists(string location) => inner.Exists(location);
        public override string ReadAllText(string location)
        {
            if (!ReadFails)
                return inner.ReadAllText(location);

            ReadFails = false;
            throw new IOException("The manifest could not be read (simulated).");
        }

        public override void WriteAllText(string location, string content) => inner.WriteAllText(location, content);
        public override PendingCommit PrepareCommit(string location, string content) => inner.PrepareCommit(location, content);
        public override bool Commit(PendingCommit pending)
        {
            committed = SweepFails;
            var landed = inner.Commit(pending);
            if (!CommitLandsButFails)
                return landed;

            CommitLandsButFails = false;
            return false;
        }

        public override bool Delete(string location) => inner.Delete(location);
        public override DateTime? LastWriteUtc(string location) => inner.LastWriteUtc(location);
        public override bool BulkWriteNeedsStaging => inner.BulkWriteNeedsStaging;
        public override void PromoteStaged(string stagingLocation, string finalLocation) => inner.PromoteStaged(stagingLocation, finalLocation);
        public override void EnsureFolderFor(string location) => inner.EnsureFolderFor(location);
    }

    private const string MainName = "agent-test";
    private const string ScopedName = "scoped-test";

    private readonly string root = Path.Combine(Path.GetTempPath(), $"hawta-scoped-{Guid.NewGuid():N}");
    private readonly ManualClock clock = new();
    private readonly List<SnapshotAgentEvent> events = [];

    // What the two sources hold now. A test changes these and lets the next cycle pick it up.
    private readonly List<(string Key, string Code, int Quantity)> widgets = [("W1", "alpha", 1), ("W2", "beta", 2)];
    private readonly List<(string Key, string Code, int Quantity)> gadgets = [("G1", "gamma", 3)];

    private string WriteDbPath => Path.Combine(root, "write.duckdb");
    private string MainDir => Path.Combine(root, "publish");
    private string ScopedDir => Path.Combine(root, "scoped");

    public ScopedPublishTests() => Directory.CreateDirectory(root);

    public void Dispose()
    {
        try { Directory.Delete(root, recursive: true); } catch { /* Windows file-lock stragglers */ }
    }

    private static readonly SnapshotTableDefinition Widget = new("Widget",
        [new SnapshotColumn("Code", "VARCHAR"), new SnapshotColumn("Quantity", "INTEGER")]);

    private static readonly SnapshotTableDefinition Gadget = new("Gadget",
        [new SnapshotColumn("Code", "VARCHAR"), new SnapshotColumn("Quantity", "INTEGER")]);

    private static Func<SnapshotSourceContext, SnapshotMergeResult> IngestOf(
        string key, SnapshotTableDefinition table, Func<IEnumerable<(string Key, string Code, int Quantity)>> rows,
        string? scope = null) => context =>
    {
        var staging = context.Store.CreateStagingTable(table);
        foreach (var row in rows())
        {
            context.Store.Execute(
                $"""
                INSERT INTO {staging.QualifiedName} ("Code", "Quantity", "_PrimaryKey", "_RowHash", "_SourceModified")
                SELECT "Code", "Quantity", ?, {RowHash.Expression(["Code", "Quantity"])}, NULL
                FROM (SELECT ? AS "Code", ? AS "Quantity")
                """,
                row.Key, row.Code, row.Quantity);
        }

        return SnapshotMerge.Execute(context.Store, table, staging, new SnapshotMergeOptions { Source = key, SourceScope = scope, DeletesEnabled = true });
    };

    private SourceRegistry Registry() => new(
    [
        new SnapshotSource
        {
            Key = "widgets",
            RecordIdentity = SourceRecordIdentityDescriptor.LogicalKey("Code"),
            Table = Widget,
            Cadence = TimeSpan.FromMinutes(1),
            Ingest = IngestOf("widgets", Widget, () => widgets),
        },
        new SnapshotSource
        {
            Key = "gadgets",
            RecordIdentity = SourceRecordIdentityDescriptor.LogicalKey("Code"),
            Table = Gadget,
            Cadence = TimeSpan.FromMinutes(1),
            Ingest = IngestOf("gadgets", Gadget, () => gadgets),
        },
    ]);

    private SnapshotScopedPublish Scoped(PublishStore? store = null, params string[] tables) => new()
    {
        SnapshotName = ScopedName,
        PublishDirectory = ScopedDir,
        Store = store,
        Tables = tables.Length == 0 ? ["Gadget"] : tables,
    };

    private SnapshotAgentLoop Loop(params SnapshotScopedPublish[] scoped) => Loop(Registry(), scoped);

    // The write store's own storage credential: what lets it export into a container. One per agent.
    private string? azureConnectionString;

    private SnapshotAgentLoop Loop(SourceRegistry registry, params SnapshotScopedPublish[] scoped) =>
        Loop(registry, TimeSpan.FromMinutes(1), store: null, scoped);

    [Fact]
    public async Task SortColumns_OfATableOutsideTheSet_AreLeftOut()
    {
        widgets.Insert(0, ("W0", "zeta", 0));
        gadgets.Insert(0, ("G0", "zeta", 0));
        sortColumns = new Dictionary<string, IReadOnlyList<string>> { ["Widget"] = ["Code"], ["gadget"] = ["Code"] };
        using var loop = Loop(Scoped());
        var cycle = await loop.RunCycleAsync(TestContext.Current.CancellationToken);

        Assert.Null(Assert.Single(cycle.ScopedPublishes).Error);
        var gadget = PublishedSnapshot.ReadNewest(ScopedDir, ScopedName)!.Tables.Single();
        Assert.Equal("gamma,zeta", Query(gadget, "string_agg(\"Code\", ',' ORDER BY file_row_number)", "file_row_number = true"));
    }

    private IReadOnlyDictionary<string, IReadOnlyList<string>>? sortColumns;

    private SnapshotAgentLoop Loop(
        SourceRegistry registry, TimeSpan publishCadence, PublishStore? store, params SnapshotScopedPublish[] scoped) =>
        new(new SnapshotAgentOptions
        {
            Registry = registry,
            AzureConnectionString = azureConnectionString,
            WriteDatabasePath = WriteDbPath,
            PublishDirectory = MainDir,
            PublishStore = store,
            SnapshotName = MainName,
            PublishCadence = publishCadence,
            SortColumns = sortColumns,
            TimeProvider = clock,
            OnEvent = events.Add,
            ScopedPublishes = scoped,
        }, cosmosClient: null);

    private async Task<SnapshotAgentCycle> NextCycle(SnapshotAgentLoop loop)
    {
        clock.Advance(TimeSpan.FromMinutes(1));
        return await loop.RunCycleAsync(TestContext.Current.CancellationToken);
    }

    private static long LiveRows(PublishedTableManifest table, string directory)
    {
        using var consumer = new DuckDB.NET.Data.DuckDBConnection("Data Source=:memory:");
        consumer.Open();
        using var command = consumer.CreateCommand();
        command.CommandText = $"SELECT count(*) FROM {table.ReadParquetSql(directory)} WHERE \"_Deleted\" = false";
        return Convert.ToInt64(command.ExecuteScalar());
    }

    private int ManifestsIn(string directory, string snapshotName) =>
        Directory.Exists(directory) ? Directory.GetFiles(directory, snapshotName + "-*.json").Length : 0;

    [Fact]
    public async Task AScopedSet_CarriesOnlyItsTables_AndIsReadLikeTheMainOne()
    {
        using var loop = Loop(Scoped());

        var cycle = await loop.RunCycleAsync(TestContext.Current.CancellationToken);

        // The main set is what it always was: both tables.
        Assert.Equal(SnapshotPublishStatus.Published, cycle.Publish!.Status);
        var main = PublishedSnapshot.ReadNewest(MainDir, MainName)!;
        Assert.Equal(["Gadget", "Widget"], main.Tables.Select(table => table.Table).Order());

        // The scoped set is a published set of its own: a reader resolves it by its own name, or by latest.json,
        // finds one table, and reads it from files that sit beside that manifest.
        var run = Assert.Single(cycle.ScopedPublishes);
        Assert.Equal((ScopedName, SnapshotPublishStatus.Published), (run.SnapshotName, run.Publish!.Status));
        Assert.Null(run.Error);

        var scoped = PublishedSnapshot.ReadNewest(ScopedDir, ScopedName)!;
        var gadget = Assert.Single(scoped.Tables);
        Assert.Equal("Gadget", gadget.Table);
        Assert.Equal(1L, LiveRows(gadget, ScopedDir));
        Assert.All(gadget.Resolve(ScopedDir), file => Assert.True(File.Exists(file), file));

        // Its manifest says nothing about the rest of the estate: not the other table, not the other source,
        // and none of the agent's memory that the main manifest carries for a cold start.
        var latest = File.ReadAllText(Path.Combine(ScopedDir, "latest.json"));
        Assert.Contains("\"Gadget\"", latest);
        Assert.DoesNotContain("widget", latest, StringComparison.OrdinalIgnoreCase);
        Assert.Null(scoped.SourceStamps);
        Assert.Null(scoped.SourceCursors);
        Assert.Equal(["gadgets"], scoped.SourceRuns!.Select(run => run.SourceKey));
        Assert.Equal(["gadgets", "widgets"], main.SourceRuns!.Select(run => run.SourceKey).Order());

        // Nothing of the other table is in the scoped place, under any name.
        Assert.DoesNotContain(Directory.GetFileSystemEntries(ScopedDir, "*", SearchOption.AllDirectories),
            entry => entry.Contains("Widget", StringComparison.OrdinalIgnoreCase));

        // And the publisher recorded both publishes, told apart by name.
        using var store = SnapshotStore.Open(new SnapshotStoreOptions { DatabasePath = WriteDbPath });
        Assert.Equal(1L, store.ExecuteScalar("""SELECT count(*) FROM meta.PublishRuns WHERE "SnapshotName" = ? AND "Status" = 'Published'""", ScopedName));
        Assert.Equal(1L, store.ExecuteScalar("""SELECT count(*) FROM meta.PublishRuns WHERE "SnapshotName" = ? AND "Status" = 'Published'""", MainName));
    }

    [Fact]
    public async Task ACycleThatChangesNoneOfItsTables_DoesNotTouchItsStore()
    {
        var watched = new WatchedStore(new LocalPublishStore(ScopedDir));
        using var loop = Loop(Scoped(watched));

        await loop.RunCycleAsync(TestContext.Current.CancellationToken);
        var afterTheFirstPublish = watched.TimesMadeReady;
        Assert.True(afterTheFirstPublish > 0);
        Assert.Equal(1, ManifestsIn(ScopedDir, ScopedName));

        // Nothing changed at all: the main publish finds nothing to do, and the scoped place is not asked.
        var quiet = await NextCycle(loop);
        Assert.Equal(SnapshotPublishStatus.SkippedNoChanges, quiet.Publish!.Status);
        Assert.Empty(quiet.ScopedPublishes);
        Assert.Equal(afterTheFirstPublish, watched.TimesMadeReady);

        // The other table changed: the main set is published again, the scoped place is still not asked.
        widgets.Add(("W3", "delta", 4));
        var other = await NextCycle(loop);
        Assert.Equal(["Widget"], other.Publish!.TablesExported);
        Assert.Empty(other.ScopedPublishes);
        Assert.Equal(afterTheFirstPublish, watched.TimesMadeReady);
        Assert.Equal(1, ManifestsIn(ScopedDir, ScopedName));

        // Its own table changed: now it is published again, with the new row.
        gadgets.Add(("G2", "epsilon", 5));
        var own = await NextCycle(loop);
        var run = Assert.Single(own.ScopedPublishes);
        Assert.Equal(["Gadget"], run.Publish!.TablesExported);
        Assert.True(watched.TimesMadeReady > afterTheFirstPublish);
        Assert.Equal(2, ManifestsIn(ScopedDir, ScopedName));
        Assert.Equal(2L, LiveRows(PublishedSnapshot.ReadNewest(ScopedDir, ScopedName)!.Tables.Single(), ScopedDir));
    }

    [Fact]
    public async Task AScopedPlaceThatFails_NeverFailsTheCycle_AndIsTriedAgainAtTheNextPublish()
    {
        var watched = new WatchedStore(new LocalPublishStore(ScopedDir)) { Down = true };
        using var loop = Loop(Scoped(watched));

        var cycle = await loop.RunCycleAsync(TestContext.Current.CancellationToken);

        // The cycle ran and the main set is published, as if there were no scoped set.
        Assert.True(cycle.GateAcquired);
        Assert.Equal(SnapshotPublishStatus.Published, cycle.Publish!.Status);
        Assert.NotNull(PublishedSnapshot.ReadNewest(MainDir, MainName));

        // The failure is on the cycle's report, an error event, and a row of the publish runs under its own name.
        var failed = Assert.Single(cycle.ScopedPublishes);
        Assert.Null(failed.Publish);
        Assert.IsType<IOException>(failed.Error);
        var raised = Assert.Single(events, e => e.Level == SnapshotAgentEventLevel.Error);
        Assert.Contains(ScopedName, raised.Message);
        Assert.Contains("not affected", raised.Message);
        Assert.False(Directory.Exists(ScopedDir));

        // Still down at the next publish, with nothing changed: it is tried again, not forgotten.
        var again = await NextCycle(loop);
        Assert.Equal(SnapshotPublishStatus.SkippedNoChanges, again.Publish!.Status);
        Assert.NotNull(Assert.Single(again.ScopedPublishes).Error);

        // The place comes back: the next publish brings it up to date, though no table changed in between.
        watched.Down = false;
        var healed = await NextCycle(loop);
        Assert.Equal(SnapshotPublishStatus.Published, Assert.Single(healed.ScopedPublishes).Publish!.Status);
        Assert.Equal(1L, LiveRows(PublishedSnapshot.ReadNewest(ScopedDir, ScopedName)!.Tables.Single(), ScopedDir));

        // And after that it is left alone again.
        Assert.Empty((await NextCycle(loop)).ScopedPublishes);

        loop.Dispose();
        using var store = SnapshotStore.Open(new SnapshotStoreOptions { DatabasePath = WriteDbPath });
        Assert.Equal(2L, store.ExecuteScalar("""SELECT count(*) FROM meta.PublishRuns WHERE "SnapshotName" = ? AND "Status" = 'Failed:Exception'""", ScopedName));
        Assert.Equal(0L, store.ExecuteScalar("""SELECT count(*) FROM meta.PublishRuns WHERE "SnapshotName" = ? AND "Status" <> 'Published'""", MainName));
    }

    [Fact]
    public async Task ANewProcess_AsksItsPlaceOnce_AndPublishesNothingWhenNothingChanged()
    {
        using (var first = Loop(Scoped()))
            await first.RunCycleAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, ManifestsIn(ScopedDir, ScopedName));

        // A restart that keeps the write database. What the scoped place holds is not known to the new process,
        // so it looks once, finds its set current, and writes nothing.
        var watched = new WatchedStore(new LocalPublishStore(ScopedDir));
        using var second = Loop(Scoped(watched));

        var cycle = await second.RunCycleAsync(TestContext.Current.CancellationToken);
        Assert.Equal(SnapshotPublishStatus.SkippedNoChanges, Assert.Single(cycle.ScopedPublishes).Publish!.Status);
        var afterTheLook = watched.TimesMadeReady;
        Assert.True(afterTheLook > 0);
        Assert.Equal(1, ManifestsIn(ScopedDir, ScopedName));

        Assert.Empty((await NextCycle(second)).ScopedPublishes);
        Assert.Equal(afterTheLook, watched.TimesMadeReady);
    }

    [Fact]
    public async Task AfterAWipedStart_TheScopedSetIsRebuiltWithTheMainOne_AndStaysWhatItWas()
    {
        using (var first = Loop(Scoped()))
            await first.RunCycleAsync(TestContext.Current.CancellationToken);
        var before = PublishedSnapshot.ReadNewest(ScopedDir, ScopedName)!.Tables.Single();

        // What a production host does before starting: the write database is deleted. The store is rebuilt from
        // the MAIN set; the scoped set is never read for that.
        foreach (var file in new[] { WriteDbPath, WriteDbPath + ".wal" })
            if (File.Exists(file)) File.Delete(file);

        using var second = Loop(Scoped());
        var cycle = await second.RunCycleAsync(TestContext.Current.CancellationToken);

        Assert.True(cycle.ColdStartRebuild);
        Assert.DoesNotContain(events, e => e.Level == SnapshotAgentEventLevel.Error);
        var after = PublishedSnapshot.ReadNewest(ScopedDir, ScopedName)!.Tables.Single();
        Assert.Equal((before.RowCount, before.StateHash), (after.RowCount, after.StateHash));
        Assert.Equal(1L, LiveRows(after, ScopedDir));
    }

    [Fact]
    public async Task TwoScopedSets_EachCarryTheirOwnTables_AndOneFailingDoesNotStopTheOther()
    {
        var down = new WatchedStore(new LocalPublishStore(Path.Combine(root, "scoped-a"))) { Down = true };
        var widgetsOnly = new SnapshotScopedPublish { SnapshotName = "scoped-a", PublishDirectory = down.Root, Store = down, Tables = ["Widget"] };
        var both = new SnapshotScopedPublish { SnapshotName = "scoped-b", PublishDirectory = Path.Combine(root, "scoped-b"), Tables = ["Widget", "Gadget"] };
        using var loop = Loop(widgetsOnly, both);

        var cycle = await loop.RunCycleAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["scoped-a", "scoped-b"], cycle.ScopedPublishes.Select(run => run.SnapshotName));
        Assert.NotNull(cycle.ScopedPublishes[0].Error);
        Assert.Equal(SnapshotPublishStatus.Published, cycle.ScopedPublishes[1].Publish!.Status);
        Assert.Equal(["Gadget", "Widget"],
            PublishedSnapshot.ReadNewest(both.PublishDirectory, "scoped-b")!.Tables.Select(table => table.Table).Order());
    }

    [Fact]
    public void AScopedPublishThatCouldNotWork_OrCouldDamageAnotherSet_IsRefusedWhenTheLoopIsMade()
    {
        void Refused(string because, params SnapshotScopedPublish[] scoped)
        {
            var error = Assert.Throws<SnapshotScopedPublishConfigurationException>(() => Loop(scoped));
            Assert.Contains(because, error.Message);
        }

        SnapshotScopedPublish With(string name, string directory, params string[] tables) =>
            new() { SnapshotName = name, PublishDirectory = directory, Tables = tables };

        Refused("must be set and differ", With(MainName, ScopedDir, "Gadget"));
        Refused("must be set and differ", With("", ScopedDir, "Gadget"));
        Refused("must be set and differ", With("one", Path.Combine(root, "a"), "Gadget"), With("ONE", Path.Combine(root, "b"), "Widget"));
        Refused("names no table", With(ScopedName, ScopedDir));
        Refused("more than once", With(ScopedName, ScopedDir, "Gadget", "gadget"));
        Refused("the registry does not have", With(ScopedName, ScopedDir, "Gizmo"));

        // The main publisher's retention deletes every parquet file in its place that its manifests do not name.
        Refused("exclusively", With(ScopedName, MainDir, "Gadget"));
        Refused("exclusively", With(ScopedName, Path.Combine(MainDir, "inside"), "Gadget"));
        Refused("exclusively", With(ScopedName, root, "Gadget"));
        Refused("exclusively", With("one", Path.Combine(root, "shared"), "Gadget"), With("two", Path.Combine(root, "shared"), "Widget"));

        // A sibling whose name merely starts the same way is another place.
        using var sibling = Loop(With(ScopedName, MainDir + "-scoped", "Gadget"));
    }

    [Fact]
    public void ATableThatCanBeDeferred_CannotBeCarried()
    {
        // A table fed only by gate-wired file sources may live in the main published copy alone after a cold
        // start. A scoped publish exports from the write database, where such a table then has no rows.
        var feed = Path.Combine(root, "widgets.csv");
        File.WriteAllText(feed, "Code,Quantity\nA,1\n");
        var ingestion = new FileSnapshotIngestorOptions
        {
            Table = Widget,
            FilePath = feed,
            LogicalKey = FileLogicalKey.Single("Code"),
            ChangeGate = new SourceChangeGate(),
            MergeOptions = new SnapshotMergeOptions { Source = "file-widget", DeletesEnabled = true },
        };
        var registry = new SourceRegistry(
        [
            new SnapshotSource
            {
                Key = "file-widget",
                RecordIdentity = SourceRecordIdentityDescriptor.LogicalKey("Code"),
                Table = Widget,
                Cadence = TimeSpan.FromMinutes(1),
                Ingest = context => FileSnapshotIngestor.Ingest(context.Store, ingestion, context.FileMetadata),
                FileIngestion = ingestion,
            },
        ]);
        Assert.True(registry.IsTableDeferredCapable("Widget"));

        var error = Assert.Throws<SnapshotScopedPublishConfigurationException>(() => Loop(registry, Scoped(null, "Widget")));
        Assert.Contains("can be Deferred", error.Message);
    }

    // Orders of two owners in one table: one source, and one scope, for each owner.
    private readonly Dictionary<string, List<(string Key, string Code, int Quantity)>> orders = new()
    {
        ["north"] = [("north|1", "first", 1), ("north|2", "second", 1)],
        ["south"] = [("south|1", "secret", 9)],
    };

    private static readonly SnapshotTableDefinition Order = new("Order",
        [new SnapshotColumn("Code", "VARCHAR"), new SnapshotColumn("Quantity", "INTEGER")]);

    private SourceRegistry OrdersRegistry(bool publishWhenChanged = false) => new(
        [.. orders.Keys.Select(owner => new SnapshotSource
        {
            Key = $"orders/{owner}",
            SourceScope = owner,
            RecordIdentity = SourceRecordIdentityDescriptor.LogicalKey("Code"),
            Table = Order,
            Cadence = TimeSpan.FromMinutes(1),
            PublishWhenChanged = publishWhenChanged,
            Ingest = IngestOf($"orders/{owner}", Order, () => orders[owner], owner),
        })]);

    private SnapshotScopedPublish OrdersOf(
        string? owner, bool allScopes = false, string name = ScopedName, string? directory = null, PublishStore? store = null) => new()
    {
        SnapshotName = name, PublishDirectory = directory ?? ScopedDir, Store = store, Tables = ["Order"],
        SourceScope = owner, AllScopes = allScopes,
    };

    private long OrdersIn(string directory, string name = ScopedName) =>
        PublishedSnapshot.ReadNewest(directory, name)!.Tables.Single().RowCount;

    [Fact]
    public async Task ASetOfOneScope_CarriesOnlyThatOwnersRows_AndItsManifestDoesNotNameTheOthers()
    {
        using var loop = Loop(OrdersRegistry(), OrdersOf("north"));
        await loop.RunCycleAsync(TestContext.Current.CancellationToken);

        var set = PublishedSnapshot.ReadNewest(ScopedDir, ScopedName)!;
        var table = Assert.Single(set.Tables);
        Assert.Equal(2L, table.RowCount);
        Assert.Equal(["first", "second"], Codes(table));
        Assert.Equal(3L, PublishedSnapshot.ReadNewest(MainDir, MainName)!.Tables.Single().RowCount);
        Assert.DoesNotContain("south", File.ReadAllText(Path.Combine(ScopedDir, "latest.json")), StringComparison.OrdinalIgnoreCase);

        // Another owner's change is published in the main set, and writes nothing here.
        orders["south"].Add(("south|2", "secret too", 9));
        var other = await NextCycle(loop);
        Assert.Equal(["Order"], other.Publish!.TablesExported);
        Assert.Equal(SnapshotPublishStatus.SkippedNoChanges, Assert.Single(other.ScopedPublishes).Publish!.Status);
        Assert.Equal(1, ManifestsIn(ScopedDir, ScopedName));

        // Its own change arrives, a deleted row as a tombstone.
        orders["north"].RemoveAt(0);
        orders["north"].Add(("north|3", "third", 1));
        await NextCycle(loop);
        table = PublishedSnapshot.ReadNewest(ScopedDir, ScopedName)!.Tables.Single();
        Assert.Equal((3L, 2L), (table.RowCount, LiveRows(table, ScopedDir)));
        Assert.Equal(["first", "second", "third"], Codes(table));
    }

    private object? Query(PublishedTableManifest table, string expression, string readOption = "file_row_number = false")
    {
        using var connection = new DuckDB.NET.Data.DuckDBConnection("DataSource=:memory:");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {expression} FROM read_parquet('{table.Resolve(ScopedDir).Single().Replace("'", "''")}', {readOption})";
        return command.ExecuteScalar();
    }

    private IReadOnlyList<string> Codes(PublishedTableManifest table)
    {
        using var connection = new DuckDB.NET.Data.DuckDBConnection("DataSource=:memory:");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"""SELECT "Code" FROM read_parquet('{table.Resolve(ScopedDir).Single().Replace("'", "''")}') ORDER BY 1""";
        using var reader = command.ExecuteReader();
        var codes = new List<string>();
        while (reader.Read())
            codes.Add(reader.GetString(0));
        return codes;
    }

    [Fact]
    public async Task ATableWithScopes_IsRefused_UntilTheSetSaysWhichRowsItCarries()
    {
        void Refused(string because, SourceRegistry registry, SnapshotScopedPublish scoped) =>
            Assert.Contains(because, Assert.Throws<SnapshotScopedPublishConfigurationException>(() => Loop(registry, scoped)).Message);

        Refused("Set SourceScope", OrdersRegistry(), OrdersOf(null));
        Refused("not both", OrdersRegistry(), OrdersOf("north", allScopes: true));
        Refused("The set would be empty", OrdersRegistry(), OrdersOf("west"));
        Refused("The set would be empty", OrdersRegistry(), OrdersOf("North"));
        Refused("The set would be empty", Registry(), new() { SnapshotName = ScopedName, PublishDirectory = ScopedDir, Tables = ["Gadget"], SourceScope = "north" });

        using var loop = Loop(OrdersRegistry(), OrdersOf(null, allScopes: true));
        await loop.RunCycleAsync(TestContext.Current.CancellationToken);
        Assert.Equal(3L, PublishedSnapshot.ReadNewest(ScopedDir, ScopedName)!.Tables.Single().RowCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AChangeInASourceThatPublishesWhenChanged_DoesNotWaitForThePublishCadence(bool publishWhenChanged)
    {
        using var loop = Loop(OrdersRegistry(publishWhenChanged), TimeSpan.FromMinutes(5), store: null, OrdersOf("north"));
        await loop.RunCycleAsync(TestContext.Current.CancellationToken);

        // Read again a minute later, and nothing is new: no publish.
        Assert.Null((await NextCycle(loop)).Publish);

        orders["north"].Add(("north|3", "third", 1));
        var changed = await NextCycle(loop);
        Assert.Equal(publishWhenChanged ? SnapshotPublishStatus.Published : null, changed.Publish?.Status);
        Assert.Equal(publishWhenChanged ? 3L : 2L, PublishedSnapshot.ReadNewest(ScopedDir, ScopedName)!.Tables.Single().RowCount);

        // Once is enough.
        Assert.Null((await NextCycle(loop)).Publish);
    }

    [Fact]
    public async Task APublishThatIsDueAtOnceAndFails_IsDueAgainInTheNextCycle()
    {
        var main = new WatchedStore(new LocalPublishStore(MainDir));
        using var loop = Loop(OrdersRegistry(publishWhenChanged: true), TimeSpan.FromMinutes(5), main, OrdersOf("north"));
        await loop.RunCycleAsync(TestContext.Current.CancellationToken);

        orders["north"].Add(("north|3", "third", 1));
        main.Down = true;
        await Assert.ThrowsAsync<IOException>(() => NextCycle(loop));

        main.Down = false;
        Assert.Equal(SnapshotPublishStatus.Published, (await NextCycle(loop)).Publish!.Status);
        Assert.Equal(3L, PublishedSnapshot.ReadNewest(ScopedDir, ScopedName)!.Tables.Single().RowCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AMainPublishThatFailsAfterItsCommit_StillBringsTheChangeToTheScopedSet(bool atTheCommit)
    {
        var main = new WatchedStore(new LocalPublishStore(MainDir));
        using var loop = Loop(OrdersRegistry(publishWhenChanged: true), TimeSpan.FromMinutes(5), main, OrdersOf("north"));
        await loop.RunCycleAsync(TestContext.Current.CancellationToken);

        orders["north"].Add(("north|3", "third", 1));
        (main.CommitLandsButFails, main.SweepFails) = (atTheCommit, !atTheCommit);
        await Assert.ThrowsAsync<IOException>(() => NextCycle(loop));
        Assert.Equal((4L, 2L), (OrdersIn(MainDir, MainName), OrdersIn(ScopedDir)));

        // The main set holds the change already, so this publish exports nothing.
        Assert.Equal(SnapshotPublishStatus.SkippedNoChanges, (await NextCycle(loop)).Publish!.Status);
        Assert.Equal(3L, OrdersIn(ScopedDir));
    }

    [Fact]
    public async Task AScopedSetThatACycleDidNotReach_IsPublishedInTheNextOne()
    {
        var first = new WatchedStore(new LocalPublishStore(Path.Combine(root, "first")));
        using var loop = Loop(OrdersRegistry(),
            OrdersOf("south", name: "first", directory: Path.Combine(root, "first"), store: first), OrdersOf("north"));
        await loop.RunCycleAsync(TestContext.Current.CancellationToken);

        orders["north"].Add(("north|3", "third", 1));
        using var stop = new CancellationTokenSource();
        first.OnReady = stop.Cancel;
        clock.Advance(TimeSpan.FromMinutes(1));
        try { await loop.RunCycleAsync(stop.Token); }
        catch (OperationCanceledException) { }
        Assert.Equal((4L, 2L), (OrdersIn(MainDir, MainName), OrdersIn(ScopedDir)));

        await NextCycle(loop);
        Assert.Equal(3L, OrdersIn(ScopedDir));
    }

    [Fact]
    public async Task AMergeThatIsRefused_DoesNotPublishAtOnce()
    {
        orders["south"] = [.. Enumerable.Range(0, 60).Select(n => ($"k{n}", $"c{n}", n))];
        using var loop = Loop(OrdersRegistry(publishWhenChanged: true), TimeSpan.FromMinutes(5), store: null, OrdersOf("north"));
        await loop.RunCycleAsync(TestContext.Current.CancellationToken);

        // Now north's source brings south's rows too: the wrong connection.
        orders["north"].AddRange(orders["south"]);
        var cycle = await NextCycle(loop);
        var refused = cycle.Sources.Single(run => run.SourceKey == "orders/north").Merge!;
        Assert.Equal((SnapshotMergeStatus.AbortedMassAdoption, 60L), (refused.Status, refused.RowsRescoped));
        Assert.Null(cycle.Publish);
    }

    [Theory]
    [InlineData(ScopedName)]
    [InlineData("scoped-north")]
    public async Task APlaceThatHoldsOtherRows_IsRefusedByASetOfOneScope(string name)
    {
        using (var all = Loop(OrdersRegistry(), OrdersOf(null, allScopes: true)))
            await all.RunCycleAsync(TestContext.Current.CancellationToken);
        var before = Directory.GetFileSystemEntries(ScopedDir, "*", SearchOption.AllDirectories).Order().ToList();

        var store = new WatchedStore(new LocalPublishStore(ScopedDir));
        using var loop = Loop(OrdersRegistry(), OrdersOf("north", name: name, store: store));
        var cycle = await loop.RunCycleAsync(TestContext.Current.CancellationToken);
        Assert.Contains("new, empty place", Assert.Single(cycle.ScopedPublishes).Error!.Message);

        // A manifest that cannot be read this time does not open the way.
        store.ReadFails = true;
        Assert.NotNull(Assert.Single((await NextCycle(loop)).ScopedPublishes).Error);

        Assert.Contains(events, entry => entry.Level == SnapshotAgentEventLevel.Error && entry.Exception!.Message.Contains("new, empty place"));
        Assert.DoesNotContain(events, entry => entry.Message.Contains("new, empty place"));
        Assert.Equal(before, Directory.GetFileSystemEntries(ScopedDir, "*", SearchOption.AllDirectories).Order());
    }

    [Fact]
    public async Task TheHighestChangeSequence_OfASetOfOneScope_IsThatOfItsOwnRows()
    {
        using var loop = Loop(OrdersRegistry(), OrdersOf("north"));
        await loop.RunCycleAsync(TestContext.Current.CancellationToken);

        // South's rows get higher numbers than north's.
        for (var n = 2; n < 20; n++)
            orders["south"].Add(($"south|{n}", $"more {n}", 9));
        await NextCycle(loop);
        orders["north"].Add(("north|3", "third", 1));
        await NextCycle(loop);
        orders["south"].Add(("south|20", "last", 9));
        await NextCycle(loop);

        var set = PublishedSnapshot.ReadNewest(ScopedDir, ScopedName)!;
        var own = Convert.ToInt64(Query(set.Tables.Single(), "max(\"_ChangeSequence\")"));
        Assert.Equal(own, set.ChangeSequenceHighWatermark);
        Assert.True(own < PublishedSnapshot.ReadNewest(MainDir, MainName)!.ChangeSequenceHighWatermark);
    }

    [Fact]
    public async Task AnyScopeText_SelectsExactlyItsOwnRows()
    {
        const string odd = "O'Brien \\ \"x\" ? $1 {0} ñ";
        orders[odd] = [("odd|1", "odd", 1)];
        using var loop = Loop(OrdersRegistry(), OrdersOf(odd));
        await loop.RunCycleAsync(TestContext.Current.CancellationToken);
        Assert.Equal(["odd"], Codes(PublishedSnapshot.ReadNewest(ScopedDir, ScopedName)!.Tables.Single()));

        foreach (var other in new[] { "", " ", "north ", "NORTH" })
            Assert.Throws<SnapshotScopedPublishConfigurationException>(() => Loop(OrdersRegistry(), OrdersOf(other)));
    }

    [Fact]
    public async Task ASetOfOneScope_WithNoRows_SaysSo()
    {
        orders["north"].Clear();
        using var loop = Loop(OrdersRegistry(), OrdersOf("north"));
        await loop.RunCycleAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0L, OrdersIn(ScopedDir));
        Assert.Contains(events, entry => entry.Level == SnapshotAgentEventLevel.Warning && entry.Message.Contains("no row has the scope 'north'"));
    }

    /// <summary>
    /// The layout a reader with a narrow grant is given: one container, the scoped set under one prefix, and the
    /// reader's own files under another. Needs Azurite on 127.0.0.1:10000 and skips without it.
    /// </summary>
    [Fact]
    public async Task InAContainer_TheScopedSetStaysUnderItsPrefix_AndLeavesTheNeighbouringBlobsAlone()
    {
        const string developmentStorage = "UseDevelopmentStorage=true";
        Assert.SkipWhen(!AzuriteIsUp(developmentStorage), "Azurite is not listening on 127.0.0.1:10000.");

        var container = new Azure.Storage.Blobs.BlobContainerClient(developmentStorage, "hawta-scoped-" + Guid.NewGuid().ToString("N"));
        container.Create(cancellationToken: TestContext.Current.CancellationToken);
        try
        {
            // What the reader put beside the set, including a parquet file of its own.
            container.GetBlobClient("inbox/from-the-reader.jsonl").Upload(BinaryData.FromString("{}\n"), overwrite: false, TestContext.Current.CancellationToken);
            container.GetBlobClient("inbox/Gadget/not-ours.parquet").Upload(BinaryData.FromString("not parquet"), overwrite: false, TestContext.Current.CancellationToken);

            azureConnectionString = developmentStorage;
            var store = new BlobPublishStore(developmentStorage, container.Name, "published");
            var scoped = new SnapshotScopedPublish { SnapshotName = ScopedName, PublishDirectory = store.Root, Store = store, Tables = ["Gadget"], KeepPublishes = 2 };
            using var loop = Loop(scoped);

            var first = Assert.Single((await loop.RunCycleAsync(TestContext.Current.CancellationToken)).ScopedPublishes);
            Assert.True(first.Error is null, first.Error?.ToString());
            Assert.Equal(SnapshotPublishStatus.Published, first.Publish!.Status);

            // Enough changes for retention to delete an old set under the prefix.
            for (var n = 0; n < 3; n++)
            {
                gadgets.Add(($"N{n}", $"new-{n}", n));
                Assert.Equal(SnapshotPublishStatus.Published, Assert.Single((await NextCycle(loop)).ScopedPublishes).Publish!.Status);
            }

            var names = container.GetBlobs(cancellationToken: TestContext.Current.CancellationToken).Select(blob => blob.Name).ToList();
            Assert.Contains("published/latest.json", names);
            Assert.Equal(2, names.Count(name => name.StartsWith($"published/{ScopedName}-", StringComparison.Ordinal)));
            Assert.Equal(2, names.Count(name => name.StartsWith("published/Gadget/", StringComparison.Ordinal)));
            Assert.Contains("inbox/from-the-reader.jsonl", names);
            Assert.Contains("inbox/Gadget/not-ours.parquet", names);
            Assert.All(names, name => Assert.True(name.StartsWith("published/", StringComparison.Ordinal) || name.StartsWith("inbox/", StringComparison.Ordinal), name));

            var published = PublishedSnapshot.ReadNewest(store, ScopedName)!;
            Assert.Equal(4L, Assert.Single(published.Tables).RowCount);
        }
        finally
        {
            try { container.DeleteIfExists(); } catch { /* Azurite may be gone */ }
        }
    }

    private static bool AzuriteIsUp(string developmentStorage)
    {
        try
        {
            var options = new Azure.Storage.Blobs.BlobClientOptions();
            options.Retry.MaxRetries = 0;
            options.Retry.NetworkTimeout = TimeSpan.FromSeconds(2);
            new Azure.Storage.Blobs.BlobServiceClient(developmentStorage, options).GetProperties();
            return true;
        }
        catch
        {
            return false;
        }
    }
}
