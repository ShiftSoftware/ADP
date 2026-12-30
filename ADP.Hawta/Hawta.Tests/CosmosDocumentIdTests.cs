using System.Net;
using Xunit;

namespace ShiftSoftware.ADP.Hawta.Tests;

public sealed class CosmosDocumentIdTests : IDisposable
{
    private readonly TestSnapshot snapshot = new();
    private readonly RecordingContainer container = new();

    public void Dispose() => snapshot.Dispose();

    [Theory]
    [InlineData("265/65 R17", "265|65 R17")]
    [InlineData("Z265/65/R17", "Z265|65|R17")]
    [InlineData("a\\b?c#d", "a|b|c|d")]
    [InlineData("90915-YZZD4 M|P%", "90915-YZZD4 M|P%")]
    public void From_ReplacesTheRestrictedCharacters_AndNothingElse(string text, string id) =>
        Assert.Equal(id, CosmosDocumentId.From(text));

    [Theory]
    [InlineData("265/65 R17")]
    [InlineData("265\\65 R17")]
    [InlineData("265?65 R17")]
    [InlineData("265#65 R17")]
    public async Task ARowWhoseIdHasARestrictedCharacter_StopsAlone_BeforeAnythingIsSent(string key)
    {
        snapshot.Merge([(key, "tire", 1), ("90915-YZZD4", "filter", 2)]);

        var result = await Pump(id => id);

        Assert.Equal((1, 1), (result.Upserted, result.Failed));
        Assert.Equal(["upsert 90915-YZZD4"], container.Calls);
        var error = snapshot.Scalar<string>(
            "SELECT \"_ReplicationError\" FROM data.\"Widget\" WHERE \"_PrimaryKey\" = ?", key);
        Assert.Contains($"id '{key}'", error);
        Assert.Contains("CosmosDocumentId.From", error);
        Assert.Equal(1, snapshot.Store.CountDirtyRows(snapshot.Table));
    }

    [Fact]
    public async Task WithAnIdFromTheRule_TheRowIsSent_AndItsDocumentIsDeletedWithTheRow()
    {
        snapshot.Merge([("265/65 R17", "tire", 1), ("90915-YZZD4", "filter", 2)]);
        await Pump(CosmosDocumentId.From);

        snapshot.Merge([("90915-YZZD4", "filter", 2)]);
        var result = await Pump(CosmosDocumentId.From);

        Assert.Equal((1, 0), (result.Deleted, result.Failed));
        Assert.Equal("delete 265|65 R17", container.Calls[^1]);
        Assert.Equal(0, snapshot.Store.CountDirtyRows(snapshot.Table));
    }

    [Fact]
    public async Task ADocumentWrittenBeforeTheRule_IsStillAskedToBeDeleted_WhenItsRowGetsASafeId()
    {
        snapshot.Merge([("265/65 R17", "tire", 1)]);
        snapshot.Store.Execute(
            "UPDATE data.\"Widget\" SET \"_ReplicationStamp\" = " +
            "'{\"families\":{\"Widget\":{\"id\":\"265/65 R17\",\"pk\":[\"265/65 R17\"]}}}'");

        await Pump(CosmosDocumentId.From);

        Assert.Equal(["delete 265/65 R17", "upsert 265|65 R17"], container.Calls);
    }

    private Task<ReplicationRunResult> Pump(Func<string, string> id) =>
        new CosmosSnapshotReplicator(new SnapshotReplicationStateStore(snapshot.Store), container).RunOnceAsync(
            new CosmosSnapshotReplicatorOptions
            {
                Table = snapshot.Table,
                Families =
                [
                    new CosmosFamilyMapping
                    {
                        Family = "Widget",
                        Database = "TestDatabase",
                        Container = "Widgets",
                        Map = row => new CosmosDocument
                        {
                            Id = id(row.PrimaryKey),
                            PartitionKey = [row.PrimaryKey],
                            Body = new Dictionary<string, object?> { ["Code"] = row.Values["Code"] },
                        },
                    },
                ],
            },
            TestContext.Current.CancellationToken);

    private sealed class RecordingContainer : ICosmosSnapshotTransport, ICosmosSnapshotContainer
    {
        public List<string> Calls { get; } = [];
        public bool SharesRequests => false;

        public ICosmosSnapshotContainer GetContainer(string database, string container) => this;

        public Task<CosmosTransportResponse> UpsertAsync(CosmosDocument document, CancellationToken cancellationToken) =>
            Record($"upsert {document.Id}");

        public Task<CosmosTransportResponse> UpsertAloneAsync(CosmosDocument document, CancellationToken cancellationToken) =>
            Record($"upsert {document.Id}");

        public Task<CosmosTransportResponse> DeleteAsync(string id, IReadOnlyList<object?> partitionKey, CancellationToken cancellationToken) =>
            Record($"delete {id}");

        public Task<CosmosTransportResponse> DeleteAloneAsync(string id, IReadOnlyList<object?> partitionKey, CancellationToken cancellationToken) =>
            Record($"delete {id}");

        private Task<CosmosTransportResponse> Record(string call)
        {
            Calls.Add(call);
            return Task.FromResult(new CosmosTransportResponse(HttpStatusCode.OK, true, 1, RetryAfter: null, ErrorMessage: null));
        }
    }
}
