using Npgsql;

using Tablegate.Core;

namespace Tablegate.Server;

public sealed record TableSummary(string Table, string Description, int Columns);

public sealed record ColumnInfo(string Name, string Type, bool Nullable, string Description, string? Masked);

public sealed record TableDescription(string Table, string Description, IReadOnlyList<ColumnInfo> Columns);

/// <summary>
/// What list_tables and describe_table show: the allowlisted tables and columns, with their types and
/// descriptions from the database's own comments. A column the database has but the allowlist
/// doesn't is never shown, so the assistant isn't told about something it can't use.
/// </summary>
public sealed class Catalog(ReaderDatabase reader, Allowlist allowlist)
{
    private const string ColumnsSql = """
        SELECT c.relname, coalesce(obj_description(c.oid, 'pg_class'), ''),
               a.attname, format_type(a.atttypid, a.atttypmod), NOT a.attnotnull,
               coalesce(col_description(c.oid, a.attnum), '')
        FROM pg_class c
        JOIN pg_namespace n ON n.oid = c.relnamespace
        JOIN pg_attribute a ON a.attrelid = c.oid AND a.attnum > 0 AND NOT a.attisdropped
        WHERE n.nspname = $1 AND c.relkind IN ('r', 'v', 'm', 'p') AND has_table_privilege(c.oid, 'SELECT')
        ORDER BY c.relname, a.attnum
        """;

    public async Task<IReadOnlyList<TableSummary>> ListAsync(CancellationToken cancellationToken = default)
    {
        var tables = await LoadAsync(cancellationToken);
        return [.. tables.Values.OrderBy(t => t.Table, StringComparer.Ordinal).Select(t => new TableSummary(t.Table, t.Description, t.Columns.Count))];
    }

    /// <summary>Null when the table isn't on the allowlist or the reader can't see it.</summary>
    public async Task<TableDescription?> DescribeAsync(string table, CancellationToken cancellationToken = default)
    {
        var tables = await LoadAsync(cancellationToken);
        return tables.GetValueOrDefault(table.Trim().ToLowerInvariant());
    }

    private async Task<Dictionary<string, TableDescription>> LoadAsync(CancellationToken cancellationToken)
    {
        var found = new Dictionary<string, (string Description, List<ColumnInfo> Columns)>(StringComparer.Ordinal);
        await using var command = reader.Source.CreateCommand(ColumnsSql);
        command.Parameters.Add(new NpgsqlParameter { Value = allowlist.Schema });
        await using var row = await command.ExecuteReaderAsync(cancellationToken);
        while (await row.ReadAsync(cancellationToken))
        {
            var tableName = row.GetString(0);
            var columnName = row.GetString(2);
            if (!allowlist.TryGetTable(tableName, out var allowed) || !allowed.HasColumn(columnName))
            {
                continue;
            }

            if (!found.TryGetValue(tableName, out var table))
            {
                var description = row.GetString(1);
                table = (description.Length > 0 ? description : allowed.Description, []);
                found[tableName] = table;
            }

            table.Columns.Add(new ColumnInfo(columnName, row.GetString(3), row.GetBoolean(4), row.GetString(5),
                allowed.Masked.GetValueOrDefault(columnName)));
        }

        return found.ToDictionary(t => t.Key, t => new TableDescription(t.Key, t.Value.Description, t.Value.Columns), StringComparer.Ordinal);
    }
}
