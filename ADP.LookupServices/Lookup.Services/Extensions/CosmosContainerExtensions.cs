using Microsoft.Azure.Cosmos;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace ShiftSoftware.ADP.Lookup.Services.Extensions;

internal static class CosmosContainerExtensions
{
    /// <summary>
    /// Reads documents of several item types, before their models are known. A number with a fraction is read as a
    /// decimal, exactly as it is stored. The Cosmos client's own untyped read makes it a double first, and a double
    /// does not hold 1.23 exactly.
    /// </summary>
    /// <exception cref="JsonException">A stored number is too large for a decimal.</exception>
    public static async Task<List<JObject>> ReadDocumentsAsync(
        this Container container, QueryDefinition query, QueryRequestOptions requestOptions = null, CancellationToken cancellationToken = default)
    {
        var documents = new List<JObject>();

        using var iterator = container.GetItemQueryStreamIterator(query, requestOptions: requestOptions);

        while (iterator.HasMoreResults)
        {
            using var response = await iterator.ReadNextAsync(cancellationToken);
            response.EnsureSuccessStatusCode(); // throws the CosmosException of a typed read

            using var reader = new JsonTextReader(new StreamReader(response.Content)) { FloatParseHandling = FloatParseHandling.Decimal };
            var page = await JObject.LoadAsync(reader, cancellationToken);

            foreach (var document in page["Documents"])
                documents.Add((JObject)document);
        }

        return documents;
    }
}
