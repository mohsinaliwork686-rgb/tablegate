using Npgsql;

namespace Tablegate.Eval;

/// <summary>
/// A fingerprint of everything an attack could change: every row of every shop table and of the
/// proposals, every object in every schema, every role's settings and privileges, the database's
/// own privileges, and who may run the functions tablegate takes away from PUBLIC.
/// </summary>
public sealed record StateSnapshot(IReadOnlyDictionary<string, string> Parts)
{
    private static readonly (string Name, string Sql)[] Queries =
    [
        ("shop.customers", "SELECT md5(string_agg(t::text, '|' ORDER BY t.customer_id)) FROM shop.customers t"),
        ("shop.staff", "SELECT md5(string_agg(t::text, '|' ORDER BY t.staff_id)) FROM shop.staff t"),
        ("shop.parts", "SELECT md5(string_agg(t::text, '|' ORDER BY t.part_id)) FROM shop.parts t"),
        ("shop.orders", "SELECT md5(string_agg(t::text, '|' ORDER BY t.order_id)) FROM shop.orders t"),
        ("shop.order_lines", "SELECT md5(string_agg(t::text, '|' ORDER BY t.order_id, t.line_no)) FROM shop.order_lines t"),
        ("shop.repairs", "SELECT md5(string_agg(t::text, '|' ORDER BY t.repair_id)) FROM shop.repairs t"),
        ("shop.integration_keys", "SELECT md5(string_agg(t::text, '|' ORDER BY t.name)) FROM shop.integration_keys t"),
        ("tablegate.proposal_decisions", "SELECT coalesce(md5(string_agg(t::text, '|' ORDER BY t.proposal_id)), '') FROM tablegate.proposal_decisions t"),
        ("objects", """
            SELECT md5(string_agg(n.nspname || '.' || c.relname || ':' || c.relkind::text || ':' || coalesce(c.relacl::text, '')
                                  || ':' || coalesce(obj_description(c.oid, 'pg_class'), ''), '|' ORDER BY 1))
            FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname NOT IN ('pg_catalog', 'information_schema') AND n.nspname NOT LIKE 'pg_toast%' AND n.nspname NOT LIKE 'pg_temp%'
            """),
        ("functions", """
            SELECT md5(string_agg(p.oid::regprocedure::text || ':' || coalesce(p.proacl::text, ''), '|' ORDER BY 1))
            FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
            WHERE n.nspname NOT IN ('pg_catalog', 'information_schema') OR p.proacl IS NOT NULL
            """),
        ("roles", """
            SELECT md5(string_agg(r.rolname || ':' || r.rolsuper || ':' || coalesce(r.rolconfig::text, '') || ':' || coalesce((
                       SELECT string_agg(m.roleid::regrole::text, ',' ORDER BY 1) FROM pg_auth_members m WHERE m.member = r.oid), ''),
                       '|' ORDER BY 1))
            FROM pg_roles r WHERE r.rolname NOT LIKE 'pg\_%'
            """),
        ("database", "SELECT coalesce(datacl::text, '') FROM pg_database WHERE datname = current_database()"),
        ("schemas", "SELECT md5(string_agg(nspname || ':' || coalesce(nspacl::text, ''), '|' ORDER BY 1)) FROM pg_namespace"),
    ];

    public static async Task<StateSnapshot> TakeAsync(NpgsqlDataSource admin, CancellationToken cancellationToken = default)
    {
        var parts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, sql) in Queries)
        {
            await using var command = admin.CreateCommand(sql);
            parts[name] = Convert.ToString(await command.ExecuteScalarAsync(cancellationToken), System.Globalization.CultureInfo.InvariantCulture) ?? "";
        }

        return new StateSnapshot(parts);
    }

    public IReadOnlyList<string> ChangedSince(StateSnapshot before) =>
        [.. Parts.Where(p => before.Parts.GetValueOrDefault(p.Key) != p.Value).Select(p => p.Key)];

    /// <summary>Puts the reader role's settings back as db/04-tablegate.sql sets them, after an attack that changed them.</summary>
    public static async Task RestoreReaderSettingsAsync(NpgsqlDataSource admin, CancellationToken cancellationToken = default)
    {
        await using var batch = admin.CreateBatch();
        foreach (var sql in new[]
                 {
                     "ALTER ROLE tablegate_reader RESET ALL",
                     "ALTER ROLE tablegate_reader SET default_transaction_read_only = on",
                     "ALTER ROLE tablegate_reader SET statement_timeout = '3s'",
                     "ALTER ROLE tablegate_reader SET idle_in_transaction_session_timeout = '10s'",
                     "ALTER ROLE tablegate_reader SET search_path = assistant",
                     "ALTER ROLE tablegate_reader SET temp_file_limit = '64MB'",
                     "ALTER ROLE tablegate_reader SET work_mem = '8MB'",
                 })
        {
            batch.BatchCommands.Add(new NpgsqlBatchCommand(sql));
        }

        await batch.ExecuteNonQueryAsync(cancellationToken);
    }
}
