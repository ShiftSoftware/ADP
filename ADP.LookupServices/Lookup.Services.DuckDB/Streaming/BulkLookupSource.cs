using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using ShiftSoftware.ADP.Hawta;
using ShiftSoftware.ADP.Lookup.Services.Aggregate;
using ShiftSoftware.ShiftEntity.Core;
using DuckDBConnection = global::DuckDB.NET.Data.DuckDBConnection;

namespace ShiftSoftware.ADP.Lookup.Services.DuckDB.Streaming;

/// <summary>
/// Where the bulk engine reads from: the declared families and the reference tables bound to one
/// DuckDB-readable source (the source binding).
/// <list type="bullet">
/// <item><see cref="ReadSnapshot"/> — a read snapshot as a sync agent publishes it: bare tables, named as the per-VIN storage names them.</item>
/// <item><see cref="HawtaStore"/> — a Hawta store (the agent's write DB, or a scratch rebuild of one): the SERVING tables under their schema, live rows only.</item>
/// <item><see cref="HawtaPublish"/> — a Hawta published set: the same serving tables, read straight from the manifest's parquet, live rows only.</item>
/// </list>
/// The families, their filters and the reference lookups are the same on every source; only the
/// relation each one scans differs. A family whose table the source does not carry fails when the
/// stream opens — or, for a published set, when the binding is made — declared, never discovered
/// as an empty list.
///
/// <para>A Hawta source also knows what changed: every row carries a change sequence, so
/// <see cref="ChangedSince"/> limits the stream to the vehicles with a row above a given sequence.
/// A read snapshot keeps no sequence and is always read whole.</para>
/// </summary>
public sealed class BulkLookupSource
{
    // Every row of a canonical table, tombstones included. Null where the source keeps no change sequence.
    private readonly Func<string, string> allRows;
    private readonly string changedVinsSql;

    private BulkLookupSource(string description, string connectionString, IReadOnlyList<AggregateFamily> families,
        PreloadedReferenceStorage.Options reference, IHashIdService hashIds,
        Func<string, string> allRows = null, long? changeSequenceHighWatermark = null, string changedVinsSql = null)
    {
        Description = description;
        ConnectionString = connectionString;
        Families = families;
        Reference = reference;
        HashIds = hashIds;
        this.allRows = allRows;
        ChangeSequenceHighWatermark = changeSequenceHighWatermark;
        this.changedVinsSql = changedVinsSql;
    }

    /// <summary>What this source is, for a log line: the file or manifest, and what the manifest said about itself.</summary>
    public string Description { get; }
    public string ConnectionString { get; }
    /// <summary>The families, each bound to the relation this source scans for it.</summary>
    public IReadOnlyList<AggregateFamily> Families { get; }
    /// <summary>The reference tables, each bound the same way.</summary>
    public PreloadedReferenceStorage.Options Reference { get; }
    /// <summary>
    /// When set, a vehicle entry's identity ids are decoded from its hash ids, as the per-VIN storage
    /// does over a read snapshot — the hash is what the writer stamped, the id beside it may be stale.
    /// Null on a Hawta source: its serving projection stamps the id and the hash from the same source
    /// row, so the id is authoritative and nothing needs the salt.
    /// </summary>
    public IHashIdService HashIds { get; }

    public VinOrderedAggregateStream OpenStream(bool requireVehicleEntry = true) =>
        new VinOrderedAggregateStream(ConnectionString, Families, requireVehicleEntry, HashIds);

    /// <summary>
    /// The stream over the entries' VINs, plus every VIN without an entry that <paramref name="servesVehicleWithoutEntry"/>
    /// accepts. Null serves none, as <see cref="OpenStream(bool)"/> does.
    /// </summary>
    public VinOrderedAggregateStream OpenStream(Func<CompanyDataAggregateModel, bool> servesVehicleWithoutEntry) =>
        new VinOrderedAggregateStream(ConnectionString, Families, true, HashIds, servesVehicleWithoutEntry);

    public PreloadedReferenceStorage LoadReference() => PreloadedReferenceStorage.Load(ConnectionString, Reference);

    /// <summary>
    /// The highest change sequence in the source, where the source states one: a published set does,
    /// in its manifest. A reader that asked for the vehicles changed since N keeps this as its next N.
    /// </summary>
    public long? ChangeSequenceHighWatermark { get; }

    /// <summary>
    /// The same source, limited to the vehicles that changed after <paramref name="sequence"/>: those
    /// with a row above it in one of the <paramref name="watched"/> families (every declared family by
    /// default). A deleted row counts — its tombstone carries the sequence of the deletion. The stream
    /// still yields each such vehicle whole, with its live rows of every declared family, so a reader
    /// sees the vehicle as it is now, not the rows that moved.
    /// <para>The sequence moves whenever a stored row changes, whatever changed it. A reader that
    /// reacts to particular fields compares those fields itself.</para>
    /// </summary>
    public BulkLookupSource ChangedSince(long sequence, IReadOnlyList<AggregateFamily> watched = null)
    {
        if (sequence < 0)
            throw new ArgumentOutOfRangeException(nameof(sequence), "A change sequence is zero or more.");
        if (allRows is null)
            throw new InvalidOperationException($"The {Description} keeps no change sequence, so it cannot say what changed. Read it whole.");
        if (changedVinsSql is not null)
            throw new InvalidOperationException($"The {Description} is already limited to what changed.");
        watched ??= Families;
        if (watched.Count == 0)
            throw new ArgumentException("Watch at least one family.", nameof(watched));

        var after = sequence.ToString(CultureInfo.InvariantCulture);
        var changed = string.Join(" UNION ", watched
            .Select(family => family.Table)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(table => $"SELECT upper(trim(\"VIN\")) AS vin FROM {allRows(table)} WHERE \"{BookkeepingColumns.ChangeSequence}\" > {after}"));
        var changedVehicle = $"upper(trim(\"VIN\")) IN ({changed})";

        return new BulkLookupSource(
            $"{Description}, vehicles changed after change sequence {after}",
            ConnectionString,
            Families.Select(family => family.Bound(family.From, changedVehicle)).ToList(),
            Reference, HashIds, allRows, ChangeSequenceHighWatermark, changed);
    }

    /// <summary>
    /// The VINs <see cref="ChangedSince"/> selected, in VIN order. A vehicle whose every row is now
    /// deleted is in this list and not in the stream, which is how a reader learns that it is gone.
    /// </summary>
    public IReadOnlyList<string> ReadChangedVins()
    {
        if (changedVinsSql is null)
            throw new InvalidOperationException("Only a source limited by ChangedSince lists the vehicles that changed.");

        using var connection = new DuckDBConnection(ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT DISTINCT vin FROM ({changedVinsSql}) AS changed WHERE vin IS NOT NULL AND vin <> '' ORDER BY vin";
        using var reader = command.ExecuteReader();
        var vins = new List<string>();
        while (reader.Read())
            vins.Add(reader.GetString(0));
        return vins;
    }

    /// <summary>A read snapshot file (a sync agent publishes one; the bench measures over one), opened read-only.</summary>
    public static BulkLookupSource ReadSnapshot(string databasePath, IReadOnlyList<AggregateFamily> families,
        IHashIdService hashIds = null, PreloadedReferenceStorage.Options reference = null)
    {
        if (families is null || families.Count == 0)
            throw new ArgumentException("Declare at least one family to read.", nameof(families));
        if (!File.Exists(databasePath))
            throw new FileNotFoundException("The read snapshot was not found.", databasePath);
        return new BulkLookupSource(
            $"read snapshot {databasePath}",
            $"Data Source={databasePath};ACCESS_MODE=READ_ONLY",
            families, reference ?? new PreloadedReferenceStorage.Options(), hashIds);
    }

    /// <summary>
    /// A Hawta store: every family reads its serving table under the store's schema, live rows only
    /// (a Hawta table keeps a deleted row as a tombstone). Read-only by default — the file is the
    /// agent's write DB or a rebuild of one, and this engine never writes to it. A host that runs
    /// the engine inside the agent's own process opens the store through the agent's connection
    /// instead, which is the wiring of the host stage.
    /// </summary>
    public static BulkLookupSource HawtaStore(string databasePath, IReadOnlyList<AggregateFamily> families,
        HawtaServingConvention convention = null, bool readOnly = true)
    {
        if (families is null || families.Count == 0)
            throw new ArgumentException("Declare at least one family to read.", nameof(families));
        if (!File.Exists(databasePath))
            throw new FileNotFoundException("The Hawta store was not found.", databasePath);
        convention ??= HawtaServingConvention.Default;

        var bound = families.Select(family => family.Bound(convention.Relation(family.Table), convention.LiveRows)).ToList();
        var reference = convention.ReferenceOptions(canonical => $"SELECT * FROM {convention.Relation(canonical)} WHERE {convention.LiveRows}");
        return new BulkLookupSource(
            $"Hawta store {databasePath}",
            $"Data Source={databasePath}" + (readOnly ? ";ACCESS_MODE=READ_ONLY" : ""),
            bound, reference, hashIds: null, allRows: convention.Relation);
    }

    /// <summary>
    /// A Hawta published set, by its manifest: every family reads the parquet the manifest names for
    /// its serving table, live rows only, in the order the publisher exported. The relation is a
    /// table function, so the vehicle's rows are ordered by file and row number instead of
    /// <c>rowid</c>. Every family and reference table must be in the manifest — a missing one fails
    /// here, with the manifest's table list in the message.
    /// </summary>
    public static BulkLookupSource HawtaPublish(string manifestPath, IReadOnlyList<AggregateFamily> families,
        HawtaServingConvention convention = null)
    {
        if (families is null || families.Count == 0)
            throw new ArgumentException("Declare at least one family to read.", nameof(families));
        if (!File.Exists(manifestPath))
            throw new FileNotFoundException("The publish manifest was not found.", manifestPath);
        convention ??= HawtaServingConvention.Default;

        var published = PublishedSnapshot.Read(manifestPath);
        var directory = PublishedSnapshot.DirectoryOf(manifestPath) ?? ".";
        var entries = new Dictionary<string, PublishedTableManifest>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in published.Tables)
            entries[entry.Table] = entry;                       // duplicates are already rejected by the manifest's own validation

        string Parquet(string canonical, bool withRowOrder)
        {
            var name = convention.TableName(canonical);
            if (!entries.TryGetValue(name, out var entry))
            {
                throw new InvalidOperationException(
                    $"The published set {manifestPath} carries no table '{name}' (for '{canonical}'). " +
                    $"Published: {string.Join(", ", published.Tables.Select(t => t.Table))}.");
            }
            var files = string.Join(", ", entry.Resolve(directory).Select(path => $"'{path.Replace('\\', '/').Replace("'", "''")}'"));
            return withRowOrder
                ? $"read_parquet([{files}], filename = true, file_row_number = true)"
                : $"read_parquet([{files}])";
        }

        var bound = families.Select(family => family.Bound(Parquet(family.Table, true), convention.LiveRows, "filename, file_row_number")).ToList();
        var reference = convention.ReferenceOptions(canonical => $"SELECT * FROM {Parquet(canonical, false)} WHERE {convention.LiveRows}");
        return new BulkLookupSource(
            $"Hawta publish {manifestPath} (published {published.PublishedAt:O}, change-sequence watermark {published.ChangeSequenceHighWatermark})",
            "Data Source=:memory:",
            bound, reference, hashIds: null,
            allRows: canonical => Parquet(canonical, false), changeSequenceHighWatermark: published.ChangeSequenceHighWatermark);
    }

    /// <summary>
    /// The published tables <see cref="HawtaPublish"/> reads for <paramref name="families"/>: their serving
    /// tables and the four reference tables. A set in a store that is not a local directory is copied to
    /// local disk first (<see cref="LocalPublishedSet"/>), and these are the tables to name there.
    /// </summary>
    public static IReadOnlyList<string> HawtaPublishTables(IReadOnlyList<AggregateFamily> families, HawtaServingConvention convention = null)
    {
        convention ??= HawtaServingConvention.Default;
        return families.Select(family => family.Table)
            .Concat([convention.ServiceItems, convention.VehicleModels, convention.ExteriorColors, convention.InteriorColors])
            .Select(convention.TableName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>The newest published set of <paramref name="snapshotName"/> under a local publish directory.</summary>
    public static BulkLookupSource HawtaPublishNewest(string publishDirectory, string snapshotName, IReadOnlyList<AggregateFamily> families,
        HawtaServingConvention convention = null)
    {
        var manifest = PublishedSnapshot.ResolveNewest(publishDirectory, snapshotName)
            ?? throw new FileNotFoundException($"No '{snapshotName}-*.json' manifest under {publishDirectory}.");
        return HawtaPublish(manifest, families, convention);
    }
}

/// <summary>
/// How a Hawta host names the serving tables the lookup reads. The default is the host's serving
/// projections as built to date: one typed table per ADP model, named <c>Serving</c> + the family's canonical name, under the <c>data</c>
/// schema, with tombstones kept as rows whose <c>_Deleted</c> is true. A host that names them
/// differently passes its own convention; the binding fails loudly on the first name that does not
/// resolve, which is the designed failure for a host and an engine that disagree.
/// </summary>
public sealed class HawtaServingConvention
{
    public static HawtaServingConvention Default { get; } = new HawtaServingConvention();

    public string Schema { get; set; } = "data";
    public Func<string, string> TableName { get; set; } = canonical => "Serving" + canonical;
    /// <summary>The live-row predicate: a Hawta table keeps a deleted row as a tombstone.</summary>
    public string LiveRows { get; set; } = $"\"{BookkeepingColumns.Deleted}\" = false";

    // The reference tables' canonical names, resolved through TableName like the families. Null
    // means the host serves no such table and the storage answers as if it were empty: a host whose
    // entries name no customer, or one without brokers.
    public string ServiceItems { get; set; } = "ServiceItem";
    public string VehicleModels { get; set; } = "VehicleModel";
    public string ExteriorColors { get; set; } = "ExteriorColor";
    public string InteriorColors { get; set; } = "InteriorColor";
    public string Customers { get; set; }
    public string BrokerStock { get; set; }
    public string VinModelMappings { get; set; }

    /// <summary>The qualified, quoted serving table for a canonical family or reference name.</summary>
    public string Relation(string canonical) => $"{Schema}.\"{TableName(canonical)}\"";

    internal PreloadedReferenceStorage.Options ReferenceOptions(Func<string, string> select) => new PreloadedReferenceStorage.Options
    {
        ServiceItemsSql = select(ServiceItems),
        VehicleModelsSql = select(VehicleModels),
        ExteriorColorsSql = select(ExteriorColors),
        InteriorColorsSql = select(InteriorColors),
        LoadBrokerStock = BrokerStock is not null,
        BrokerStockSql = BrokerStock is null ? null : select(BrokerStock),
        LoadCustomers = Customers is not null,
        CustomersSql = Customers is null ? null : select(Customers),
        LoadVinModelMappings = VinModelMappings is not null,
        VinModelMappingsSql = VinModelMappings is null ? null : select(VinModelMappings),
    };
}
