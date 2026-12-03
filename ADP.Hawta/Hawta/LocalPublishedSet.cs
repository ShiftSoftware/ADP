using System.Collections.Concurrent;

namespace ShiftSoftware.ADP.Hawta;

/// <summary>
/// A published set where a reader that works through the file system can bind it: the manifest's local
/// path, with the files of the tables the reader named beside it.
///
/// <para>A local publish store is read in place: nothing is copied. Any other store (a blob container)
/// is copied into a local directory in the manifest's own relative layout, so the manifest resolves its
/// files there exactly as it does in the store.</para>
///
/// <para><b>Only what changed is downloaded.</b> A published file's name carries the publish it was
/// written at and is never rewritten, and a table that did not change keeps its file from one publish to
/// the next. So a file already in the directory is that file, and opening the next publish downloads the
/// tables that changed. A download lands under a <c>.part</c> name and is renamed, so a file under its
/// own name is always whole.</para>
///
/// <para><b>One directory per reader.</b> Opening a set removes what the directory's newest manifests no
/// longer name (<c>keep</c> of them, two by default), so whoever bound the previous set can finish its
/// read. Two readers sharing a directory would remove each other's files.</para>
/// </summary>
public sealed class LocalPublishedSet
{
    private static readonly ConcurrentDictionary<string, object> DirectoryLocks = new(StringComparer.OrdinalIgnoreCase);

    private const string PartialSuffix = ".part";

    private LocalPublishedSet(string manifestPath, PublishedSnapshot manifest, bool isCopy, int filesDownloaded, long bytesDownloaded, int filesReused)
    {
        ManifestPath = manifestPath;
        Manifest = manifest;
        IsCopy = isCopy;
        FilesDownloaded = filesDownloaded;
        BytesDownloaded = bytesDownloaded;
        FilesReused = filesReused;
    }

    /// <summary>The manifest's local path: the store's own file for a local store, the copy's otherwise.</summary>
    public string ManifestPath { get; }

    public PublishedSnapshot Manifest { get; }

    /// <summary>False for a local store, which is read in place.</summary>
    public bool IsCopy { get; }

    /// <summary>Files this call downloaded.</summary>
    public int FilesDownloaded { get; }

    public long BytesDownloaded { get; }

    /// <summary>Files of the named tables that were already in the directory.</summary>
    public int FilesReused { get; }

    /// <summary>Instance-local disk for a reader's copy: <c>%TMP%/hawta/published/&lt;reader&gt;</c>.</summary>
    public static string DefaultDirectory(string reader)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reader);
        return Path.Combine(Path.GetTempPath(), "hawta", "published", reader);
    }

    /// <summary>The newest published set of <paramref name="snapshotName"/>, or null when nothing is published yet.</summary>
    public static LocalPublishedSet? OpenNewest(PublishStore store, string snapshotName, IEnumerable<string> tables, string localDirectory, int keep = 2)
    {
        var newest = PublishedSnapshot.ResolveNewest(store, snapshotName);
        return newest is null ? null : Open(store, newest, tables, localDirectory, keep);
    }

    /// <param name="manifestLocation">The manifest's location in <paramref name="store"/>.</param>
    /// <param name="tables">
    /// The tables the reader binds, as the manifest names them, in any case. A name the manifest does not
    /// carry is skipped: binding the set reports it, with the tables that are published.
    /// </param>
    /// <param name="localDirectory">This reader's own directory. Not used for a local store.</param>
    /// <param name="keep">How many of the directory's newest manifests keep their files.</param>
    public static LocalPublishedSet Open(PublishStore store, string manifestLocation, IEnumerable<string> tables, string localDirectory, int keep = 2)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(tables);
        ArgumentOutOfRangeException.ThrowIfLessThan(keep, 1);

        if (store is LocalPublishStore)
            return new LocalPublishedSet(manifestLocation, PublishedSnapshot.Read(store, manifestLocation), isCopy: false, 0, 0, 0);

        PublishPath.RequireLocal(localDirectory, $"Copying a published set to '{localDirectory}'");
        var directory = Path.GetFullPath(localDirectory);

        lock (DirectoryLocks.GetOrAdd(directory, _ => new object()))
        {
            Directory.CreateDirectory(directory);

            var manifestText = store.ReadAllText(manifestLocation);
            var localManifest = Path.Combine(directory, PublishPath.FileName(manifestLocation));
            WriteWhole(localManifest, manifestText);

            // Validated as it will be read: from the local copy.
            var manifest = PublishedSnapshot.Read(localManifest);
            var named = tables.ToHashSet(StringComparer.OrdinalIgnoreCase);

            var downloaded = 0;
            var reused = 0;
            long bytes = 0;

            foreach (var entry in manifest.Tables.Where(entry => named.Contains(entry.Table)))
            {
                foreach (var relative in entry.Location.Paths)
                {
                    var local = LocalPath(directory, relative);

                    if (File.Exists(local))
                    {
                        reused++;
                        continue;
                    }

                    Directory.CreateDirectory(Path.GetDirectoryName(local)!);
                    var partial = local + PartialSuffix;
                    store.DownloadTo(PublishPath.Combine(store.Root, relative), partial);
                    File.Move(partial, local, overwrite: true);

                    bytes += new FileInfo(local).Length;
                    downloaded++;
                }
            }

            RemoveWhatIsNoLongerNamed(directory, manifest.SnapshotName, keep);

            return new LocalPublishedSet(localManifest, manifest, isCopy: true, downloaded, bytes, reused);
        }
    }

    private static string LocalPath(string directory, string relative) =>
        Path.Combine(directory, relative.Replace('/', Path.DirectorySeparatorChar));

    private static void WriteWhole(string path, string content)
    {
        var partial = path + PartialSuffix;
        File.WriteAllText(partial, content);
        File.Move(partial, path, overwrite: true);
    }

    /// <summary>
    /// Best effort: a file a reader still holds open stays until the next call. The manifests are the
    /// directory's own copies, newest by name as in the store.
    /// </summary>
    private static void RemoveWhatIsNoLongerNamed(string directory, string snapshotName, int keep)
    {
        var manifests = PublishedSnapshot.ListManifests(directory, snapshotName);
        var kept = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var manifestPath in manifests.Take(keep))
        {
            kept.Add(Path.GetFullPath(manifestPath));

            PublishedSnapshot manifest;
            try { manifest = PublishedSnapshot.Read(manifestPath); }
            catch (InvalidDataException) { continue; }

            foreach (var relative in manifest.Tables.SelectMany(entry => entry.Location.Paths))
                kept.Add(Path.GetFullPath(LocalPath(directory, relative)));
        }

        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            if (kept.Contains(Path.GetFullPath(file)))
                continue;

            try { File.Delete(file); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
