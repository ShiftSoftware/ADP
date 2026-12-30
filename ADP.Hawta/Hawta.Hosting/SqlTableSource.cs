using System.Reflection;

namespace ShiftSoftware.ADP.Hawta.Hosting;

/// <summary>
/// Marks a property whose source column is <c>datetimeoffset</c>. The SELECT then turns it into UTC <c>datetime2</c>.
/// <para>The property itself is a <see cref="DateTime"/>: DuckDB shows a time with an offset in the time zone of the
/// session, so the same row would look changed on another machine.</para>
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class SourceOffsetDateTimeAttribute : Attribute;

/// <summary>
/// One SQL Server table that is read whole: its row type and the SELECT that fills it. The SELECT is made from the row type,
/// so the two cannot differ. It names every column and never uses <c>*</c>, which would leave out hidden columns and take in
/// new ones without anyone's decision.
/// </summary>
public sealed record SqlTableSource
{
    private SqlTableSource()
    {
    }

    /// <summary>The source's key in the registry.</summary>
    public required string Key { get; init; }

    public required SnapshotTableDefinition Table { get; init; }

    /// <summary>The table with its schema, for example <c>dbo.Orders</c>.</summary>
    public required string SourceTable { get; init; }

    public required string SelectSql { get; init; }

    public required string PrimaryKeyColumn { get; init; }

    /// <summary>The column with the row's own save date, or null when it has none.</summary>
    public string? SourceModifiedColumn { get; init; }

    /// <summary>
    /// Every property of <typeparamref name="TRow"/> has the name of its column. The two named columns must be among them.
    /// </summary>
    public static SqlTableSource For<TRow>(
        string key,
        SnapshotTableDefinition<TRow> table,
        string sourceTable,
        string primaryKeyColumn,
        string? sourceModifiedColumn)
        where TRow : new()
    {
        var path = sourceTable.Split('.');
        if (path.Length > 2)
            throw new ArgumentException($"'{sourceTable}' must be schema.table.", nameof(sourceTable));
        foreach (var part in path)
            CheckIdentifier(part, nameof(sourceTable));

        var columns = table.Columns.Select(column => column.Name).ToList();
        if (!columns.Contains(primaryKeyColumn, StringComparer.Ordinal))
            throw new ArgumentException(
                $"Source '{key}': primary key column '{primaryKeyColumn}' is not a column of table '{table.Name}'.",
                nameof(primaryKeyColumn));
        if (sourceModifiedColumn is not null && !columns.Contains(sourceModifiedColumn, StringComparer.Ordinal))
            throw new ArgumentException(
                $"Source '{key}': source-modified column '{sourceModifiedColumn}' is not a column of table '{table.Name}'.",
                nameof(sourceModifiedColumn));

        var offsetColumns = typeof(TRow)
            .GetProperties(BindingFlags.Instance | BindingFlags.Public)
            .Where(property => property.GetCustomAttribute<SourceOffsetDateTimeAttribute>() is not null)
            .Select(property => property.Name)
            .ToHashSet(StringComparer.Ordinal);

        var projections = columns.Select(column =>
        {
            CheckIdentifier(column, nameof(table));
            return offsetColumns.Contains(column)
                ? $"    CAST([{column}] AT TIME ZONE 'UTC' AS datetime2) AS [{column}]"
                : $"    [{column}]";
        });

        return new SqlTableSource
        {
            Key = key,
            Table = table,
            SourceTable = sourceTable,
            PrimaryKeyColumn = primaryKeyColumn,
            SourceModifiedColumn = sourceModifiedColumn,
            SelectSql =
                $"""
                SELECT
                {string.Join(",\n", projections)}
                FROM {sourceTable}
                """,
        };
    }

    // The names come from the app's code and never from a user. This stops a typing mistake.
    private static void CheckIdentifier(string identifier, string parameterName)
    {
        if (identifier.Length == 0 || !identifier.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            throw new ArgumentException($"'{identifier}' is not a bare SQL identifier.", parameterName);
    }
}
