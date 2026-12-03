using ShiftSoftware.ADP.Lookup.Services.DTOsAndModels.Part;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace ShiftSoftware.ADP.Lookup.Services.Services;

/// <summary>
/// The part lookup's Cosmos storage: the <c>CompanyData/Parts</c> read the lookup has always made,
/// through <see cref="PartLookupCosmosService.GetAggregatePartAsync"/>. The batch read is that same
/// read once per part, one after another, so it costs what that many single lookups cost.
/// </summary>
public class CosmosPartLookupStorageService(PartLookupCosmosService cosmos) : IPartLookupStorageService
{
    public Task<PartAggregateCosmosModel> GetAggregatePartAsync(string partNumber) =>
        cosmos.GetAggregatePartAsync(partNumber);

    public async Task<IReadOnlyDictionary<string, PartAggregateCosmosModel>> GetAggregatePartsAsync(IEnumerable<string> partNumbers)
    {
        var result = new Dictionary<string, PartAggregateCosmosModel>(StringComparer.Ordinal);

        foreach (var partNumber in (partNumbers ?? []).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal))
        {
            var aggregate = await cosmos.GetAggregatePartAsync(partNumber);
            if (aggregate is not null)
                result[partNumber] = aggregate;
        }

        return result;
    }
}
