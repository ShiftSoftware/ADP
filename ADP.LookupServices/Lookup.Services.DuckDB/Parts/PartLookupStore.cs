using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ShiftSoftware.ADP.Hawta;
using ShiftSoftware.ADP.Lookup.Services.DuckDB.Streaming;

namespace ShiftSoftware.ADP.Lookup.Services.DuckDB.Parts;

/// <summary>
/// The part tables a part store serves, by canonical name: one table per ADP part model, typed from
/// it. A Hawta host serves them as <c>Serving</c> + the canonical name (through its
/// <see cref="HawtaServingConvention"/>). Null means the store serves no such table and the lookup
/// reads it as empty: dead stock is off by default, since a host that keeps none publishes none.
/// </summary>
public sealed class PartTables
{
    public static PartTables Default { get; } = new PartTables();

    /// <summary>Typed from <c>CatalogPartModel</c>. Required: a part store without a catalog is not one.</summary>
    public string CatalogPart { get; set; } = "CatalogPart";

    /// <summary>Typed from <c>StockPartModel</c>, one row per part and location.</summary>
    public string StockPart { get; set; } = "StockPart";

    /// <summary>Typed from <c>CompanyDeadStockPartModel</c>, one row per part and company branch.</summary>
    public string CompanyDeadStockPart { get; set; }
}

/// <summary>
/// Where the DuckDB part lookup reads: the relation of each part table and the live-row predicate,
/// bound to a read snapshot file, a Hawta store or a Hawta published set the way
/// <see cref="BulkLookupSource"/> binds the vehicle families. A table the store does not carry fails
/// loudly: at the first read for a database file, when the binding is made for a published set.
/// </summary>
public sealed class PartLookupStore
{
    private PartLookupStore(string description, string connectionString,
        string catalogParts, string stockParts, string deadStockParts, string liveRows)
    {
        Description = description;
        ConnectionString = connectionString;
        CatalogParts = catalogParts ?? throw new ArgumentException("A part store needs a catalog table.");
        StockParts = stockParts;
        DeadStockParts = deadStockParts;
        LiveRows = liveRows;
    }

    /// <summary>What this store is, for a log line.</summary>
    public string Description { get; }

    /// <summary>The DuckDB connection string each read opens (and closes) its own connection with.</summary>
    public string ConnectionString { get; }

    /// <summary>The SQL relation of each table; null for a table the store does not serve.</summary>
    public string CatalogParts { get; }
    public string StockParts { get; }
    public string DeadStockParts { get; }

    /// <summary>The predicate that keeps a table's live rows; null where the store keeps no tombstones.</summary>
    public string LiveRows { get; }

    public override string ToString() => Description;

    /// <summary>A read snapshot file, opened read-only: the tables under their canonical names.</summary>
    public static PartLookupStore ReadSnapshot(string databasePath, PartTables tables = null)
    {
        if (!File.Exists(databasePath))
            throw new FileNotFoundException("The read snapshot was not found.", databasePath);
        tables ??= PartTables.Default;

        static string Quoted(string table) => table is null ? null : $"\"{table}\"";
        return new PartLookupStore(
            $"read snapshot {databasePath}",
            $"Data Source={databasePath};ACCESS_MODE=READ_ONLY",
            Quoted(tables.CatalogPart), Quoted(tables.StockPart), Quoted(tables.CompanyDeadStockPart), liveRows: null);
    }

    /// <summary>
    /// A Hawta store: each table is its serving table under the store's schema, live rows only.
    /// Read-only by default: this lookup never writes to the store.
    /// </summary>
    public static PartLookupStore HawtaStore(string databasePath, HawtaServingConvention convention = null,
        PartTables tables = null, bool readOnly = true)
    {
        if (!File.Exists(databasePath))
            throw new FileNotFoundException("The Hawta store was not found.", databasePath);
        convention ??= HawtaServingConvention.Default;
        tables ??= PartTables.Default;

        string Relation(string table) => table is null ? null : convention.Relation(table);
        return new PartLookupStore(
            $"Hawta store {databasePath}",
            $"Data Source={databasePath}" + (readOnly ? ";ACCESS_MODE=READ_ONLY" : ""),
            Relation(tables.CatalogPart), Relation(tables.StockPart), Relation(tables.CompanyDeadStockPart),
            convention.LiveRows);
    }

    /// <summary>
    /// A Hawta published set, by its manifest: each table reads the parquet the manifest names for its
    /// serving table, live rows only. Every table this lookup reads must be in the manifest: a missing
    /// one fails here, with the manifest's own table list in the message.
    /// </summary>
    public static PartLookupStore HawtaPublish(string manifestPath, HawtaServingConvention convention = null,
        PartTables tables = null)
    {
        if (!File.Exists(manifestPath))
            throw new FileNotFoundException("The publish manifest was not found.", manifestPath);
        convention ??= HawtaServingConvention.Default;
        tables ??= PartTables.Default;

        var published = PublishedSnapshot.Read(manifestPath);
        var directory = PublishedSnapshot.DirectoryOf(manifestPath) ?? ".";
        var entries = new Dictionary<string, PublishedTableManifest>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in published.Tables)
            entries[entry.Table] = entry;

        string Parquet(string canonical)
        {
            if (canonical is null)
                return null;
            var name = convention.TableName(canonical);
            if (!entries.TryGetValue(name, out var entry))
            {
                throw new InvalidOperationException(
                    $"The published set {manifestPath} carries no table '{name}' (for '{canonical}'). " +
                    $"Published: {string.Join(", ", published.Tables.Select(t => t.Table))}.");
            }
            var files = string.Join(", ", entry.Resolve(directory).Select(path => $"'{path.Replace('\\', '/').Replace("'", "''")}'"));
            return $"read_parquet([{files}])";
        }

        return new PartLookupStore(
            $"Hawta publish {manifestPath} (published {published.PublishedAt:O})",
            "Data Source=:memory:",
            Parquet(tables.CatalogPart), Parquet(tables.StockPart), Parquet(tables.CompanyDeadStockPart),
            convention.LiveRows);
    }

    /// <summary>The newest published set of <paramref name="snapshotName"/> under a local publish directory.</summary>
    public static PartLookupStore HawtaPublishNewest(string publishDirectory, string snapshotName,
        HawtaServingConvention convention = null, PartTables tables = null)
    {
        var manifest = PublishedSnapshot.ResolveNewest(publishDirectory, snapshotName)
            ?? throw new FileNotFoundException($"No '{snapshotName}-*.json' manifest under {publishDirectory}.");
        return HawtaPublish(manifest, convention, tables);
    }
}
