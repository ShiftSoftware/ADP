using Microsoft.Extensions.Configuration;

namespace ShiftSoftware.ADP.Hawta.Hosting;

/// <summary>
/// Whether a start may delete the write database. Two conditions guard it, because the path is a text in a settings file:
/// <c>WipeOnStart</c> must be true, and the file must be on the machine's own disk. Data that somebody keeps is on a share,
/// in a repository or in a folder that a person chose, and none of these is ever deleted.
/// </summary>
/// <param name="Reason">Says which condition failed, or that both passed. It is always logged.</param>
internal sealed record WipeOnStart(bool Wipe, string Reason)
{
    public static WipeOnStart Read(IConfigurationSection section, string writeDatabasePath, IReadOnlyList<string>? localRoots = null)
    {
        if (!section.GetValue("WipeOnStart", false))
            return new(false, $"{section.Path}:WipeOnStart is absent or false, and it defaults to false (gate 1: the wipe is opt-in per deployment)");

        var roots = localRoots ?? LocalRoots();
        if (!roots.Any(root => IsUnder(writeDatabasePath, root)))
            return new(false,
                $"{section.Path}:WipeOnStart is true but the path is OUTSIDE instance-local disk " +
                $"({string.Join(" or ", roots)}): gate 2 refused to delete it. The write DB belongs on " +
                "instance-local disk; a path anywhere else is a configuration error, and deleting it " +
                "could destroy data this agent does not own");

        return new(true, $"{section.Path}:WipeOnStart is true and the path is instance-local: both gates passed");
    }

    /// <summary>The folders that end with the machine, so nobody can be keeping data there.</summary>
    internal static IReadOnlyList<string> LocalRoots() => [LocalData, Path.GetTempPath()];

    /// <summary>Not verified: on Linux the folder may not exist yet, and the answer would be an empty text.</summary>
    internal static string LocalData { get; } = Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);

    private static bool IsUnder(string path, string root)
    {
        if (string.IsNullOrWhiteSpace(root))
            return false;

        // The separator at the end keeps C:\local-data out of C:\local.
        static string Normalize(string value) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(value)) + Path.DirectorySeparatorChar;

        try
        {
            return Normalize(path).StartsWith(
                Normalize(root), OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
