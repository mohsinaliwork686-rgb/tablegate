namespace Tablegate.Core;

/// <summary>One table (in practice a view) an assistant may query, with the columns it may name.</summary>
public sealed record AllowedTable(
    string Name,
    string Description,
    IReadOnlyList<string> Columns,
    IReadOnlyDictionary<string, string> Masked)
{
    public bool HasColumn(string column) => Columns.Contains(column, StringComparer.Ordinal);
}

/// <summary>
/// The tables and columns an assistant is told about and may name in a query. It mirrors the views in
/// the database on purpose: the database decides what can be read, this list decides what may be
/// asked for, and a query has to get past both.
/// </summary>
public sealed class Allowlist
{
    private readonly Dictionary<string, AllowedTable> _tables;
    private readonly HashSet<string> _columns;

    public Allowlist(string schema, IEnumerable<AllowedTable> tables)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(schema);
        ArgumentNullException.ThrowIfNull(tables);
        Schema = schema;
        _tables = tables.ToDictionary(t => t.Name, StringComparer.Ordinal);
        _columns = [.. _tables.Values.SelectMany(t => t.Columns)];
        foreach (var table in _tables.Values)
        {
            var unknown = table.Masked.Keys.Where(c => !table.HasColumn(c)).ToList();
            if (unknown.Count > 0)
            {
                throw new ArgumentException($"{table.Name}: masked columns that aren't listed: {string.Join(", ", unknown)}");
            }
        }
    }

    /// <summary>The database schema the tables live in, such as "assistant".</summary>
    public string Schema { get; }

    public IEnumerable<AllowedTable> Tables => _tables.Values.OrderBy(t => t.Name, StringComparer.Ordinal);

    public bool TryGetTable(string name, out AllowedTable table) => _tables.TryGetValue(name, out table!);

    public bool IsTable(string name) => _tables.ContainsKey(name);

    public bool IsColumn(string name) => _columns.Contains(name);
}
