using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.SqlClient;

namespace ShiftSoftware.ADP.Hawta.Hosting;

/// <summary>
/// Thrown in place of a connection attempt, because the same server refused one a moment ago. It is not a
/// <see cref="SqlException"/>: no server was asked anything.
/// </summary>
public sealed class SqlEndpointUnreachableException : Exception
{
    internal SqlEndpointUnreachableException(string endpoint, TimeSpan age, Exception probeFailure)
        : base(
            $"'{endpoint}' refused a connection {age.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture)}s ago, " +
            "so this source was skipped rather than repeating the same wait. Nothing was sent and no data is " +
            "at risk: the source keeps the rows it already had, and the endpoint is probed for real on its " +
            $"next cadence. Underlying error: {probeFailure.Message}",
            probeFailure) =>
        Endpoint = endpoint;

    /// <summary>The server, named as in the sources' <see cref="SnapshotSource.ConcurrencyGroup"/>.</summary>
    public string Endpoint { get; }
}

/// <summary>
/// Waits once for a server that does not answer, and not once for each source on it.
///
/// <para>Without it, every source of a server that is down waits for its own connection timeout, and the whole cycle,
/// with its publish, waits for all of them. With it, the first source that fails speaks for the server for a short time
/// (the window), and the others are skipped at once. A server that answers costs nothing extra.</para>
///
/// <para>Name each server as in the sources' <see cref="SnapshotSource.ConcurrencyGroup"/>: both mean the same server. The
/// first connection that works ends the pause, and the window ends it in any case. Safe for several threads.</para>
/// </summary>
public sealed class SqlEndpointBreaker
{
    private readonly record struct Outage(Exception Failure, long ObservedAt);

    private readonly ConcurrentDictionary<string, Outage> outages = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, object> gates = new(StringComparer.OrdinalIgnoreCase);
    private readonly TimeSpan window;
    private readonly int? connectTimeoutSeconds;
    private readonly Func<string, DbConnection> connectionFactory;

    /// <param name="window">
    /// How long one failure speaks for its server. Longer than the reads of one cycle need to start (seconds), and shorter than
    /// the shortest cadence of a source that uses it. Otherwise a server that is back is skipped once more.
    /// </param>
    /// <param name="connectTimeoutSeconds">
    /// For connection strings that set no timeout themselves. Null leaves them as they are, with SqlClient's own 15 seconds.
    /// </param>
    public SqlEndpointBreaker(TimeSpan window, int? connectTimeoutSeconds = null)
        : this(window, connectTimeoutSeconds, static connectionString => new SqlConnection(connectionString))
    {
    }

    /// <summary>For tests, and for a server that is not a SQL Server: how a connection is made.</summary>
    public SqlEndpointBreaker(TimeSpan window, int? connectTimeoutSeconds, Func<string, DbConnection> connectionFactory)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(window, TimeSpan.Zero, nameof(window));
        if (connectTimeoutSeconds is { } seconds)
            ArgumentOutOfRangeException.ThrowIfLessThan(seconds, 1, nameof(connectTimeoutSeconds));

        this.window = window;
        this.connectTimeoutSeconds = connectTimeoutSeconds;
        this.connectionFactory = connectionFactory;
    }

    /// <summary>
    /// The connection for a source's reader. It is already open: so an error from here is about the server or the connection string,
    /// and an error in the query later never pauses the server's other sources.
    /// </summary>
    public Func<DbConnection> Connect(string endpoint, string connectionString) => () => Open(endpoint, connectionString);

    private DbConnection Open(string endpoint, string connectionString)
    {
        // One open at a time for each server: two sources that start together would otherwise both wait for the timeout. The
        // queries themselves are not in the lock.
        lock (gates.GetOrAdd(endpoint, static _ => new object()))
        {
            if (Outstanding(endpoint) is { } outstanding)
                throw new SqlEndpointUnreachableException(endpoint, outstanding.Age, outstanding.Failure);

            var connection = Make(endpoint, connectionString);
            try
            {
                connection.Open();
            }
            catch (Exception opening)
            {
                connection.Dispose();
                outages[endpoint] = new Outage(opening, Stopwatch.GetTimestamp());
                throw;
            }

            outages.TryRemove(endpoint, out _);
            return connection;
        }
    }

    // The error of a connection string that cannot be read repeats a piece of it, and that can be a piece of the password.
    private DbConnection Make(string endpoint, string connectionString)
    {
        try
        {
            return connectionFactory(ApplyConnectTimeout(connectionString));
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException)
        {
            throw new InvalidOperationException(
                $"The connection string of '{endpoint}' cannot be read ({exception.GetType().Name}). A password with a ';' or a quote " +
                "must be in quotes.");
        }
    }

    private (Exception Failure, TimeSpan Age)? Outstanding(string endpoint)
    {
        if (!outages.TryGetValue(endpoint, out var outage))
            return null;

        var age = Stopwatch.GetElapsedTime(outage.ObservedAt);
        if (age < window)
            return (outage.Failure, age);

        outages.TryRemove(endpoint, out _);
        return null;
    }

    private string ApplyConnectTimeout(string connectionString)
    {
        if (connectTimeoutSeconds is not { } seconds)
            return connectionString;

        // Not ContainsKey, which is true for every keyword that SqlClient knows. This also finds "Connection Timeout".
        var builder = new SqlConnectionStringBuilder(connectionString);
        if (builder.ShouldSerialize("Connect Timeout"))
            return connectionString;

        builder.ConnectTimeout = seconds;
        return builder.ConnectionString;
    }
}
