using Microsoft.Extensions.Configuration;
using Xunit;

namespace ShiftSoftware.ADP.Hawta.Hosting.Tests;

/// <summary>The start deletes a file that a text in the settings names. Each of the two conditions is tested alone.</summary>
public sealed class WipeOnStartTests
{
    private static readonly string Local = Path.Combine(Path.GetTempPath(), "hawta-wipe-tests", "write.duckdb");
    private static readonly string AppData = WipeOnStart.LocalRoots(homeIsShared: false)[0];

    private static WipeOnStart Wipe(string? setting, string path, bool homeIsShared = false) => WipeOnStart.Read(
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Agent:WipeOnStart"] = setting })
            .Build().GetSection("Agent"),
        path, WipeOnStart.LocalRoots(homeIsShared));

    [Fact]
    public void WithoutTheSetting_NothingIsDeleted()
    {
        var absent = Wipe(null, Local);
        Assert.False(absent.Wipe);
        Assert.Contains("defaults to false", absent.Reason);
        Assert.False(Wipe("false", Local).Wipe);
    }

    [Fact]
    public void WithTheSetting_AFileOnTheMachinesOwnDiskIsDeleted()
    {
        Assert.True(Wipe("true", Local).Wipe);
        // Where the host puts the file by itself.
        Assert.True(Wipe("true", Path.Combine(AppData, "hawta", "write.duckdb")).Wipe);
    }

    [Fact]
    public void AnyOtherPlace_IsRefused_AndTheReasonSaysSo()
    {
        var root = Path.GetPathRoot(Path.GetFullPath(Path.GetTempPath()))!;
        string[] others =
        [
            Path.Combine(root, "a-mounted-share", "write.duckdb"),
            // A name that only begins like the folder.
            Path.Combine(AppData + "-kept", "write.duckdb"),
            Path.Combine(AppData, "..", "kept", "write.duckdb"),
        ];

        Assert.All(others, path =>
        {
            var refused = Wipe("true", path);
            Assert.False(refused.Wipe, path);
            Assert.Contains("OUTSIDE instance-local disk", refused.Reason);
        });
    }

    [Fact]
    public void WhereMachinesShareTheHomeFolder_OnlyTheTemporaryFolderIsTheMachinesOwn()
    {
        Assert.False(Wipe("true", Path.Combine(AppData, "hawta", "write.duckdb"), homeIsShared: true).Wipe);
        Assert.True(Wipe("true", Local, homeIsShared: true).Wipe);
        Assert.Equal([Path.GetTempPath()], WipeOnStart.LocalRoots(homeIsShared: true));
    }

    [Fact]
    public void ANetworkPath_IsRefused()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Network paths are a Windows matter.");
        Assert.False(Wipe("true", @"\\server\share\write.duckdb").Wipe);
    }
}
