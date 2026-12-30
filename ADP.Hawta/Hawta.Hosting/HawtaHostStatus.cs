namespace ShiftSoftware.ADP.Hawta.Hosting;

public enum HawtaHostState
{
    /// <summary>The app has not started its services yet.</summary>
    NotStarted,

    /// <summary>Switched off in the settings.</summary>
    Off,

    /// <summary>
    /// Reads its settings, waits for the publish place or prepares the estate. With a <see cref="HawtaHostStatus.Failure"/>, the
    /// place did not answer or the estate could not prepare itself. The host tries again, for as long as that takes, so a health
    /// page must look at the failure too and not only for <see cref="Failed"/>.
    /// </summary>
    Starting,

    /// <summary>The loop works. A source or a send can still fail: see <see cref="IHawtaEstate.OnEvent"/> and the run log.</summary>
    Running,

    /// <summary>The loop is off because of an error, and stays off until the app starts again.</summary>
    Failed,

    /// <summary>The app is stopping, and the loop has ended.</summary>
    Stopped,
}

/// <summary>
/// The state of one host, for the health page of an app. The app goes on when a loop cannot start, so without this only the log
/// shows it. The app's services have one for each host: <c>GetServices&lt;HawtaHostStatus&gt;()</c>.
/// </summary>
public sealed class HawtaHostStatus
{
    private volatile Entry current = new(HawtaHostState.NotStarted, null);
    private volatile SnapshotAgentLoop? loop;

    internal HawtaHostStatus(string section) => Section = section;

    /// <summary>The settings section of the host.</summary>
    public string Section { get; }

    public HawtaHostState State => current.State;

    /// <summary>
    /// Why the loop is off or why its start still waits, or null. The message can hold data of a source, so do not show it to
    /// everyone.
    /// </summary>
    public Exception? Failure => current.Failure;

    /// <summary><see cref="SnapshotAgentLoop.BootStartedAt"/> of the loop, or null when there is no loop yet.</summary>
    public DateTime? BootStartedAt => loop?.BootStartedAt;

    /// <summary>
    /// <see cref="SnapshotAgentLoop.HasCompletedAServiceableCycle"/> of the loop: whether this process has worked once with the
    /// gate held. It stays false while another process holds the gate, and after a silent end until the take-over. With <c>KeepGate</c> that is until the old process ends, so
    /// do not let a swap wait for this value then: the old process may end only after the swap.
    /// </summary>
    public bool HasCompletedAServiceableCycle => loop?.HasCompletedAServiceableCycle ?? false;

    internal void Watch(SnapshotAgentLoop started) => loop = started;

    internal void Set(HawtaHostState state, Exception? failure = null) => current = new(state, failure);

    private sealed record Entry(HawtaHostState State, Exception? Failure);
}
