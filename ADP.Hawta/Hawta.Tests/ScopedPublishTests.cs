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

        public override string Root => inner.Root;

        public override void EnsureReady()
        {
            TimesMadeReady++;
            if (Down)
                throw new IOException("The scoped place is unreachable (simulated outage).");
            inner.EnsureReady();
        }

        public override IReadOnlyList<PublishEntry> List(string? relativePrefix = null) => inner.List(relativePrefix);
        public override bool Exists(string location) => inner.Exists(location);
        public override string ReadAllText(string location) => inner.ReadAllText(location);
        public override void WriteAllText(string location, string content) => inner.WriteAllText(location, content);
        public override PendingCommit PrepareCommit(string location, string content) => inner.PrepareCommit(location, content);
        public override bool Commit(PendingCommit pending) => inner.Commit(pending);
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
        string key, SnapshotTableDefinition table, Func<IEnumerable<(string Key, string Code, int Quantity)>> rows) => context =>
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

        return SnapshotMerge.Execute(context.Store, table, staging, new SnapshotMergeOptions { Source = key, DeletesEnabled = true });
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
        new(new SnapshotAgentOptions
        {
            Registry = registry,
            AzureConnectionString = azureConnectionString,
            WriteDatabasePath = WriteDbPath,
            PublishDirectory = MainDir,
            SnapshotName = MainName,
            PublishCadence = TimeSpan.FromMinutes(1),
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
