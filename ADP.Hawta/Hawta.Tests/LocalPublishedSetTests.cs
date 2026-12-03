using DuckDB.NET.Data;
using Xunit;

namespace ShiftSoftware.ADP.Hawta.Tests;

/// <summary>
/// A published set for a reader that binds it through the file system: in place for a local store,
/// a local copy of the named tables for any other, where the next publish costs only what changed.
/// </summary>
public sealed class LocalPublishedSetTests : IDisposable
{
    private readonly PublisherFixture fx = new();
    private readonly string copy = Path.Combine(Path.GetTempPath(), $"hawta-local-set-tests-{Guid.NewGuid():N}");

    public void Dispose()
    {
        fx.Dispose();
        if (Directory.Exists(copy))
            Directory.Delete(copy, recursive: true);
    }

    /// <summary>The publish directory behind a store that is not a local one, as a blob container is. It counts what it hands out.</summary>
    private sealed class RemoteStore(string directory) : PublishStore
    {
        private readonly LocalPublishStore inner = new(directory);

        public List<string> Downloads { get; } = [];

        public override string Root => inner.Root;
        public override void EnsureReady() => inner.EnsureReady();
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

        public override void DownloadTo(string location, string localPath)
        {
            Downloads.Add(location);
            inner.DownloadTo(location, localPath);
        }
    }

    private static long LiveRows(LocalPublishedSet set, string table)
    {
        var entry = set.Manifest.Tables.Single(x => x.Table == table);

        using var connection = new DuckDBConnection("Data Source=:memory:");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT count(*) FROM {entry.ReadParquetSql(PublishedSnapshot.DirectoryOf(set.ManifestPath))} WHERE \"_Deleted\" = false";
        return Convert.ToInt64(command.ExecuteScalar());
    }

    private string[] CopiedFiles() =>
        [.. Directory.EnumerateFiles(copy, "*", SearchOption.AllDirectories).Select(x => Path.GetFileName(x)!).Order()];

    [Fact]
    public void ALocalStore_IsReadInPlace()
    {
        fx.MergeWidgets(("W1", "alpha", 1));
        fx.Publish();

        var set = LocalPublishedSet.OpenNewest(new LocalPublishStore(fx.PublishDirectory), PublisherFixture.SnapshotName, ["Widget"], copy)!;

        Assert.False(set.IsCopy);
        Assert.Equal(PublishedSnapshot.ResolveNewest(fx.PublishDirectory, PublisherFixture.SnapshotName), set.ManifestPath);
        Assert.False(Directory.Exists(copy));
        Assert.Equal(1, LiveRows(set, "Widget"));
    }

    [Fact]
    public void NothingPublishedYet_IsNull()
    {
        Directory.CreateDirectory(fx.PublishDirectory);

        Assert.Null(LocalPublishedSet.OpenNewest(new RemoteStore(fx.PublishDirectory), PublisherFixture.SnapshotName, ["Widget"], copy));
    }

    [Fact]
    public void AnotherStore_IsCopied_TheNamedTablesOnly_AndTheCopyBindsLikeTheStore()
    {
        fx.MergeWidgets(("W1", "alpha", 1), ("W2", "beta", 2));
        fx.MergeGadgets(("G1", "one"));
        fx.Publish();
        var store = new RemoteStore(fx.PublishDirectory);

        var set = LocalPublishedSet.OpenNewest(store, PublisherFixture.SnapshotName, ["widget"], copy)!;

        Assert.True(set.IsCopy);
        Assert.StartsWith(Path.GetFullPath(copy), set.ManifestPath);
        Assert.Equal((1, 0), (set.FilesDownloaded, set.FilesReused));
        Assert.True(set.BytesDownloaded > 0);
        Assert.Single(store.Downloads);
        Assert.Equal(2, LiveRows(set, "Widget"));

        // The manifest and the widget's file: the gadget was not asked for.
        Assert.Equal(2, CopiedFiles().Length);
    }

    [Fact]
    public void TheNextPublish_DownloadsOnlyTheTablesThatChanged()
    {
        fx.MergeWidgets(("W1", "alpha", 1));
        fx.MergeGadgets(("G1", "one"));
        fx.Publish();
        var store = new RemoteStore(fx.PublishDirectory);

        var first = LocalPublishedSet.OpenNewest(store, PublisherFixture.SnapshotName, ["Widget", "Gadget"], copy)!;
        Assert.Equal((2, 0), (first.FilesDownloaded, first.FilesReused));

        // Opened again with nothing new: nothing is downloaded.
        var again = LocalPublishedSet.OpenNewest(store, PublisherFixture.SnapshotName, ["Widget", "Gadget"], copy)!;
        Assert.Equal((0, 2), (again.FilesDownloaded, again.FilesReused));

        fx.MergeGadgets(("G1", "one"), ("G2", "two"));
        fx.Publish();
        store.Downloads.Clear();

        var second = LocalPublishedSet.OpenNewest(store, PublisherFixture.SnapshotName, ["Widget", "Gadget"], copy)!;

        Assert.NotEqual(first.ManifestPath, second.ManifestPath);
        Assert.Equal((1, 1), (second.FilesDownloaded, second.FilesReused));
        Assert.Contains("Gadget", Assert.Single(store.Downloads));
        Assert.Equal(2, LiveRows(second, "Gadget"));
        Assert.Equal(1, LiveRows(second, "Widget"));

        // The set bound before still reads: its files are kept for one more publish.
        Assert.Equal(1, LiveRows(first, "Gadget"));
    }

    [Fact]
    public void WhatTheNewestManifestsNoLongerName_IsRemoved_WithAnInterruptedDownload()
    {
        var store = new RemoteStore(fx.PublishDirectory);
        var sets = new List<LocalPublishedSet>();

        for (var quantity = 1; quantity <= 3; quantity++)
        {
            fx.MergeWidgets(("W1", "alpha", quantity));
            fx.Publish();
            sets.Add(LocalPublishedSet.OpenNewest(store, PublisherFixture.SnapshotName, ["Widget"], copy)!);

            if (quantity == 1)
                File.WriteAllText(Path.Combine(copy, "Widget", "interrupted.parquet.part"), "half");
        }

        // Two manifests and the two widget files they name. The first publish's pair and the partial file are gone.
        var files = CopiedFiles();
        Assert.Equal(4, files.Length);
        Assert.DoesNotContain(files, x => x.EndsWith(".part"));
        Assert.False(File.Exists(sets[0].ManifestPath));
        Assert.True(File.Exists(sets[1].ManifestPath));
        Assert.Equal(1, LiveRows(sets[2], "Widget"));
    }
}
