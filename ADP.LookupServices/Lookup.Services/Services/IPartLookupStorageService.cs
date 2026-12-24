using ShiftSoftware.ADP.Lookup.Services.DTOsAndModels.Part;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace ShiftSoftware.ADP.Lookup.Services.Services;

/// <summary>
/// Where the part lookup reads a part's catalog, stock and dead-stock records. Implemented over
/// Cosmos (<see cref="CosmosPartLookupStorageService"/>, the default) and over DuckDB, which reads a
/// read snapshot, a Hawta store or a Hawta published set.
///
/// <para>A part number is matched as the lookup passes it, upper-cased. The storage does not
/// touch hyphens: the lookup asks for a number without its hyphens, and again as it was typed.</para>
/// </summary>
public interface IPartLookupStorageService
{
    /// <summary>The part's records, or null when the storage holds none for it.</summary>
    Task<PartAggregateCosmosModel> GetAggregatePartAsync(string partNumber);

    /// <summary>
    /// The records of many parts in one read. The result is keyed by the part numbers exactly as
    /// passed (blank ones are ignored); a part the storage holds nothing for is not in it.
    /// </summary>
    Task<IReadOnlyDictionary<string, PartAggregateCosmosModel>> GetAggregatePartsAsync(IEnumerable<string> partNumbers);
}
