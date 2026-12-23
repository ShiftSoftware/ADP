namespace ShiftSoftware.ADP.Hawta;

/// <summary>
/// A second published set that carries only some of the registry's tables, in a place of its own, for a reader
/// that must not be given the whole estate. It is a complete published set, with its own manifests and its own
/// stable manifest (<c>latest.json</c>), and it is read exactly like the main one.
///
/// <para><b>Why a set of its own, and not a manifest entry that points somewhere else.</b> A manifest's files sit
/// under the manifest's own directory, and <see cref="PublishedSnapshot.Read(PublishStore, string)"/> refuses
/// anything else. That is what keeps a published set relocatable and lets one grant, scoped to one place, read all
/// of it. A reader that may see two tables cannot be handed the main manifest, which names every table, so the
/// manifest it reads has to be where its files are.</para>
///
/// <para><b>How it runs.</b> In the agent's cycle, right after the main publish and under the same write gate, by
/// the same <see cref="SnapshotPublisher"/>: the tables are exported from the write database a second time. A
/// cycle in which the main publish exported none of its tables does not touch its store at all. It never fails a
/// cycle: an error is an event, and it is tried again at the next publish.</para>
///
/// <para><b>What its manifest says.</b> Its tables, and the run records of its own sources. Not the file stamps and
/// Cosmos cursors the main manifest carries: those are the agent's memory for a cold start, they name every feed,
/// and no store is ever rebuilt from a scoped set (<see cref="SnapshotPublishOptions.ScopedToItsTables"/>).</para>
///
/// <para><b>In blob storage</b> the files are written by the write database with the agent's one storage credential
/// (<see cref="SnapshotAgentOptions.AzureConnectionString"/>), so the container has to be in the same storage
/// account as the main set. A reader is then given a grant on that container alone.</para>
///
/// <para><b>What it cannot carry.</b> A table that can be Deferred
/// (<see cref="SourceRegistry.IsTableDeferredCapable"/>). Such a table's rows may exist only in the main published
/// copy, and the publisher never hydrates, so a set that has no copy of its own to carry forward could not be
/// written. The loop refuses the table when it is constructed.</para>
/// </summary>
public sealed class SnapshotScopedPublish
{
    /// <summary>
    /// Base name of this set's manifests. It must differ from the main set's name and from every other scoped
    /// publish's: <c>meta.PublishRuns</c> and the run log tell the sets apart by it.
    /// </summary>
    public required string SnapshotName { get; init; }

    /// <summary>
    /// Where this set is published. Like the main location it is owned by its publisher exclusively: retention
    /// deletes any parquet that the kept manifests do not reference. It must not be the main location, and no two
    /// sets may share one.
    /// </summary>
    public required string PublishDirectory { get; init; }

    /// <summary>
    /// The store for this set. Null means a plain local directory at <see cref="PublishDirectory"/>. Set it to a
    /// <see cref="BlobPublishStore"/> to publish into a container, or under a prefix of one.
    /// </summary>
    public PublishStore? Store { get; init; }

    /// <summary>The names of the registry's tables this set carries. At least one.</summary>
    public required IReadOnlyList<string> Tables { get; init; }

    /// <summary>
    /// Carry only the rows with this <c>_SourceScope</c>, for a reader that may see one owner's rows only. The
    /// manifest then names only that scope's sources, runs, row counts and highest change sequence. Every table of
    /// the set needs a source with exactly this scope.
    ///
    /// <para>A set that starts to use a scope, or changes it, needs a new, empty place: the publish refuses a place
    /// that already holds another set or other rows, because its reader could still open the old files.</para>
    ///
    /// <para><c>_ChangeSequence</c> counts the changes of the whole store, so gaps in it show the reader how many
    /// other changes there were, but not which rows.</para>
    ///
    /// <para>The scope should also be part of each row's key. A row that moves to another scope under the same key
    /// leaves this set without a tombstone, so a reader that keeps its own copy would keep the row.</para>
    /// </summary>
    public string? SourceScope { get; init; }

    /// <summary>
    /// Says that this set carries the rows of every scope on purpose. A set with a table whose sources have a scope
    /// must set this or <see cref="SourceScope"/>, so a forgotten setting cannot give one owner's reader every owner's
    /// rows. A table that names the owner only in a column of its own is not noticed.
    /// </summary>
    public bool AllScopes { get; init; }

    /// <summary>Published sets kept by retention in this location.</summary>
    public int KeepPublishes { get; init; } = 3;

    internal PublishStore ResolveStore() => Store ?? new LocalPublishStore(PublishDirectory);
}

/// <summary>
/// A scoped publish the loop refuses when it is constructed: one that could not work, or that could damage another
/// published set. It has a type of its own so that a host can tell it from every other configuration error, and
/// start the agent without its scoped publishes: they are an addition, and a mistake in one should not stop the
/// estate from being published.
/// </summary>
public sealed class SnapshotScopedPublishConfigurationException(string message) : ArgumentException(message);

/// <summary>What one scoped publish did in a cycle.</summary>
/// <param name="SnapshotName">The scoped set's name.</param>
/// <param name="Publish">The publisher's result. Null when it failed.</param>
/// <param name="Error">Why it failed. The cycle went on.</param>
public sealed record SnapshotAgentScopedPublishRun(string SnapshotName, SnapshotPublishResult? Publish, Exception? Error);
