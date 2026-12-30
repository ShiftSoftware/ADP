using DuckDB.NET.Data;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace ShiftSoftware.ADP.Hawta.Hosting;

/// <summary>What one loop works on: its sources and tables, and the account that it writes to.</summary>
public sealed class HawtaEstate
{
    public required SourceRegistry Registry { get; init; }

    /// <summary>
    /// The Cosmos DB account of this loop, or null for a loop that uses none. The host never takes a client from the app's
    /// services by itself: an app can hold clients of several accounts, and the wrong one would get this loop's documents.
    /// </summary>
    public required CosmosClient? Cosmos { get; init; }

    /// <summary>Adds the estate's own SQL functions to a connection of the write database. Called for every connection, after the memory limit is set.</summary>
    public Action<DuckDBConnection>? ConfigureConnection { get; init; }

    /// <summary>Further published sets with a part of the tables. One that the engine refuses is left out, with an error in the log.</summary>
    public IReadOnlyList<SnapshotScopedPublish> ScopedPublishes { get; init; } = [];
}

/// <summary>What the host gives to <see cref="IHawtaEstate.Build"/>.</summary>
public sealed class HawtaEstateContext
{
    internal HawtaEstateContext()
    {
    }

    public required IConfiguration Configuration { get; init; }

    /// <summary>The loop's settings, read and checked.</summary>
    public required HawtaHostSettings Settings { get; init; }

    public required IServiceProvider Services { get; init; }

    public required ILogger Logger { get; init; }
}

/// <summary>
/// Builds the estate of one host. The class is created when the loop starts, with its constructor arguments from the app's
/// services. An exception from it is logged and leaves the loop off. The app itself goes on.
/// <para>It lives as long as the app and the host never disposes it. A scoped service needs a scope of the estate's own.</para>
/// </summary>
public interface IHawtaEstate
{
    /// <summary>Called once, before anything is contacted or deleted. It must not contact a server either.</summary>
    HawtaEstate Build(HawtaEstateContext context);

    /// <summary>
    /// Called once, when the publish place answers and before anything is deleted or started. It may contact servers and wait.
    /// An exception leaves the loop off. The write gate is not taken yet: during a release, the old process may still work.
    /// </summary>
    Task PrepareAsync(HawtaEstate estate, HawtaEstateContext context, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Called once, after the host's own start-up line and before the first cycle: the estate's own lines for the log.</summary>
    void OnStarting(HawtaEstate estate, HawtaEstateContext context)
    {
    }

    /// <summary>
    /// Called for everything that the loop reports, after it is in the log. The loop waits for it, so it must be quick. It can
    /// be called from several threads at once.
    /// </summary>
    void OnEvent(SnapshotAgentEvent agentEvent)
    {
    }
}
