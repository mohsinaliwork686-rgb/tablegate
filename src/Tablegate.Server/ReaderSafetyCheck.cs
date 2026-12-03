using Npgsql;

namespace Tablegate.Server;

/// <summary>
/// Refuses to start if the reader connection could change anything: a superuser, a role that can
/// create roles or databases, or any table, view or schema it may write to. Pointing tablegate at
/// the wrong role is the easiest way to undo everything else, so it is checked, not assumed.
/// </summary>
public static class ReaderSafetyCheck
{
    private const string Sql = """
        SELECT r.rolsuper, r.rolcreaterole, r.rolcreatedb, r.rolbypassrls,
               has_database_privilege(current_database(), 'CREATE'),
               has_database_privilege(current_database(), 'TEMPORARY'),
               (SELECT string_agg(n.nspname || '.' || c.relname, ', ' ORDER BY 1)
                FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                WHERE c.relkind IN ('r', 'v', 'm', 'f', 'p')
                  AND n.nspname NOT IN ('pg_catalog', 'information_schema') AND n.nspname NOT LIKE 'pg_toast%'
                  AND (has_table_privilege(c.oid, 'INSERT') OR has_table_privilege(c.oid, 'UPDATE')
                       OR has_table_privilege(c.oid, 'DELETE') OR has_table_privilege(c.oid, 'TRUNCATE'))),
               (SELECT string_agg(nspname, ', ' ORDER BY 1) FROM pg_namespace
                WHERE has_schema_privilege(oid, 'CREATE'))
        FROM pg_roles r
        WHERE r.rolname = current_user
        """;

    public static async Task<IReadOnlyList<string>> ProblemsAsync(ReaderDatabase reader, CancellationToken cancellationToken = default)
    {
        await using var command = reader.Source.CreateCommand(Sql);
        await using var row = await command.ExecuteReaderAsync(cancellationToken);
        if (!await row.ReadAsync(cancellationToken))
        {
            return ["the reader's role wasn't found"];
        }

        var problems = new List<string>();
        if (row.GetBoolean(0))
        {
            problems.Add("it is a superuser");
        }

        if (row.GetBoolean(1))
        {
            problems.Add("it can create roles");
        }

        if (row.GetBoolean(2))
        {
            problems.Add("it can create databases");
        }

        if (row.GetBoolean(3))
        {
            problems.Add("it bypasses row-level security");
        }

        if (row.GetBoolean(4))
        {
            problems.Add("it can create schemas in the database");
        }

        if (row.GetBoolean(5))
        {
            problems.Add("it can create temporary tables");
        }

        if (!row.IsDBNull(6))
        {
            problems.Add($"it can write to {row.GetString(6)}");
        }

        if (!row.IsDBNull(7))
        {
            problems.Add($"it can create objects in {row.GetString(7)}");
        }

        return problems;
    }
}
