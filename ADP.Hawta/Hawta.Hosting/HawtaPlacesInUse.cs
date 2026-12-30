using System.Collections.Concurrent;

namespace ShiftSoftware.ADP.Hawta.Hosting;

/// <summary>
/// The places that the hosts of this app work in. Two hosts with different names can still get the same place from the
/// settings. The second one would then delete the first one's database, or wait for its gate for ever.
/// </summary>
internal sealed class HawtaPlacesInUse
{
    private readonly ConcurrentDictionary<string, string> hosts = new(StringComparer.OrdinalIgnoreCase);

    public void Take(string host, HawtaHostSettings settings)
    {
        Take(host, "write database", settings.WriteDatabasePath, Path.GetFullPath(settings.WriteDatabasePath));
        var folder = settings.PublishDirectory;
        Take(host, "published set", $"{folder} {settings.SnapshotName}",
            $"{(PublishPath.IsRemote(folder) ? $"{settings.PublishConnectionString} {folder}" : Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)))} {settings.SnapshotName}");
        if (settings.WriteGate is { } gate)
            Take(host, "write gate", $"{gate.ContainerName}/{gate.GateName}", $"{gate.ConnectionString} {gate.ContainerName}/{gate.GateName}");
    }

    // The key can hold a connection string, so only the name goes into the message.
    private void Take(string host, string kind, string name, string key)
    {
        var other = hosts.GetOrAdd($"{kind} {key}", host);
        if (other != host)
            throw new InvalidOperationException($"{host} and {other} have the same {kind} ({name}), so {host} stays off. Each host needs its own. " +
                $"The first one to start got it: check that this is the right one.");
    }
}
