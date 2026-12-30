using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Data.SqlClient;
using Xunit;

namespace ShiftSoftware.ADP.Hawta.Hosting.Tests;

/// <summary>
/// The failing half runs against a port that refuses for real, because what matters is what SqlClient does then. The
/// healthy half uses a connection that the test makes.
/// </summary>
public sealed class SqlEndpointBreakerTests
{
    private const string Refusing = "Server=tcp:127.0.0.1,9;Database=nothing;User ID=x;Password=y;Connect Timeout=1;Encrypt=false;Pooling=false";

    [Fact]
    public void TheFirstSource_AsksTheServer_AndTheOthersAreSkipped()
    {
        var breaker = new SqlEndpointBreaker(TimeSpan.FromMinutes(1));

        Assert.ThrowsAny<SqlException>(() => breaker.Connect("server-a", Refusing)());
        for (var source = 0; source < 3; source++)
        {
            var skipped = Assert.Throws<SqlEndpointUnreachableException>(() => breaker.Connect("server-a", Refusing)());
            Assert.Equal("server-a", skipped.Endpoint);
            Assert.IsAssignableFrom<SqlException>(skipped.InnerException);
        }

        // Another server is asked for real.
        Assert.ThrowsAny<SqlException>(() => breaker.Connect("server-b", Refusing)());
    }

    [Fact]
    public async Task AfterTheWindow_TheServerIsAskedAgain()
    {
        var breaker = new SqlEndpointBreaker(TimeSpan.FromMilliseconds(50));

        Assert.ThrowsAny<SqlException>(() => breaker.Connect("server-a", Refusing)());
        Assert.Throws<SqlEndpointUnreachableException>(() => breaker.Connect("server-a", Refusing)());
        await Task.Delay(TimeSpan.FromMilliseconds(200), TestContext.Current.CancellationToken);

        Assert.ThrowsAny<SqlException>(() => breaker.Connect("server-a", Refusing)());
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(20)]
    public void SourcesThatStartTogether_StillAskOnce(int sources)
    {
        var breaker = new SqlEndpointBreaker(TimeSpan.FromMinutes(1));
        var asked = 0;

        Parallel.For(0, sources, _ =>
        {
            try
            {
                breaker.Connect("server-a", Refusing)();
            }
            catch (SqlException)
            {
                Interlocked.Increment(ref asked);
            }
            catch (SqlEndpointUnreachableException)
            {
            }
        });

        Assert.Equal(1, asked);
    }

    [Fact]
    public void AHealthyServer_GivesEverySourceItsOwnOpenConnection()
    {
        var server = new Server();
        var breaker = new SqlEndpointBreaker(TimeSpan.FromMinutes(1), null, server.Create);
        var connections = new DbConnection[20];

        Parallel.For(0, connections.Length, index => connections[index] = breaker.Connect("server-a", "any")());

        Assert.All(connections, connection => Assert.Equal(ConnectionState.Open, connection.State));
        Assert.Equal(20, connections.Distinct().Count());
        Assert.Equal((20, 0), (server.Opened, server.Disposed));
    }

    [Fact]
    public async Task AServerThatIsBack_IsUsedAgain_AndAFailedConnectionIsDisposed()
    {
        var server = new Server { Down = true };
        var breaker = new SqlEndpointBreaker(TimeSpan.FromMilliseconds(50), null, server.Create);

        Assert.Throws<InvalidOperationException>(() => breaker.Connect("server-a", "any")());
        Assert.Throws<SqlEndpointUnreachableException>(() => breaker.Connect("server-a", "any")());
        Assert.Equal((1, 1), (server.Opened, server.Disposed));

        await Task.Delay(TimeSpan.FromMilliseconds(200), TestContext.Current.CancellationToken);
        server.Down = false;

        Assert.Equal(ConnectionState.Open, breaker.Connect("server-a", "any")().State);
        Assert.Equal(ConnectionState.Open, breaker.Connect("server-a", "any")().State);
        Assert.Equal(3, server.Opened);
    }

    [Theory]
    [InlineData("Server=a", 7)]
    [InlineData("Server=a;Connect Timeout=3", 3)]
    [InlineData("Server=a;Connection Timeout=3", 3)]
    public void TheTimeout_IsSetOnlyWhereTheConnectionStringHasNone(string connectionString, int expected)
    {
        string? used = null;
        var breaker = new SqlEndpointBreaker(TimeSpan.FromMinutes(1), 7, text =>
        {
            used = text;
            return new Server().Create(text);
        });

        breaker.Connect("server-a", connectionString)();

        Assert.Equal(expected, new SqlConnectionStringBuilder(used).ConnectTimeout);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(7)]
    public void AConnectionStringThatCannotBeRead_GivesNoPieceOfThePassword(int? timeout)
    {
        var open = new SqlEndpointBreaker(TimeSpan.FromMinutes(1), timeout).Connect("server-a", "Server=a;Password=first;second;Encrypt=true");

        var error = Assert.Throws<InvalidOperationException>(open);

        Assert.StartsWith("The connection string of 'server-a' cannot be read (ArgumentException).", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("second", error.ToString(), StringComparison.Ordinal);
    }

    private sealed class Server
    {
        private int opened;
        private int disposed;

        public bool Down { get; set; }
        public int Opened => opened;
        public int Disposed => disposed;

        public DbConnection Create(string connectionString) => new Connection(this);

        private sealed class Connection(Server server) : DbConnection
        {
            private ConnectionState state = ConnectionState.Closed;

            public override void Open()
            {
                Interlocked.Increment(ref server.opened);
                if (server.Down)
                    throw new InvalidOperationException("The server did not answer.");
                state = ConnectionState.Open;
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                    Interlocked.Increment(ref server.disposed);
                base.Dispose(disposing);
            }

            public override ConnectionState State => state;
            public override void Close() => state = ConnectionState.Closed;
            [AllowNull] public override string ConnectionString { get; set; } = "";
            public override string Database => "";
            public override string DataSource => "";
            public override string ServerVersion => "";
            public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();
            protected override DbTransaction BeginDbTransaction(IsolationLevel level) => throw new NotSupportedException();
            protected override DbCommand CreateDbCommand() => throw new NotSupportedException();
        }
    }
}

public sealed class SqlTableSourceTests
{
    public sealed class Order
    {
        public long ID { get; set; }
        public string? Name { get; set; }
        [SourceOffsetDateTime] public DateTime LastSaveDate { get; set; }
    }

    private static readonly SnapshotTableDefinition<Order> Orders = new("Orders");

    [Fact]
    public void TheSelect_NamesEveryColumn_AndTurnsTimesWithAnOffsetIntoUtc()
    {
        var source = SqlTableSource.For("sql-orders", Orders, "dbo.Orders", "ID", "LastSaveDate");

        Assert.Equal(
            "SELECT\n    [ID],\n    [Name],\n    CAST([LastSaveDate] AT TIME ZONE 'UTC' AS datetime2) AS [LastSaveDate]\nFROM dbo.Orders",
            source.SelectSql.ReplaceLineEndings("\n"));
        Assert.Equal(("sql-orders", "ID", "LastSaveDate", "dbo.Orders"),
            (source.Key, source.PrimaryKeyColumn, source.SourceModifiedColumn, source.SourceTable));
    }

    [Theory]
    [InlineData("dbo.Orders", "NotAColumn", null)]
    [InlineData("dbo.Orders", "ID", "NotAColumn")]
    [InlineData("dbo.Orders; DROP TABLE x", "ID", null)]
    [InlineData("server.dbo.Orders", "ID", null)]
    public void WrongNames_AreRefused(string table, string key, string? modified) =>
        Assert.Throws<ArgumentException>(() => SqlTableSource.For("sql-orders", Orders, table, key, modified));
}
