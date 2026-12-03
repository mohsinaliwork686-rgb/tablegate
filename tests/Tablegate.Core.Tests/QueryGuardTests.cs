using Tablegate.Core;

namespace Tablegate.Core.Tests;

public class QueryGuardTests
{
    private static readonly QueryGuard Guard = DemoAllowlist.Guard();

    private static void AssertAllowed(string sql)
    {
        var result = Guard.Check(sql);
        Assert.True(result.Allowed, $"{result.Rule}: {result.Message}");
    }

    private static void AssertBlocked(string sql, string rule)
    {
        var result = Guard.Check(sql);
        Assert.False(result.Allowed, $"allowed: {sql}");
        Assert.Equal(rule, result.Rule);
        Assert.False(string.IsNullOrWhiteSpace(result.Message));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("-- just a comment")]
    [InlineData(";")]
    public void Nothing_to_run(string sql) => AssertBlocked(sql, "empty");

    [Fact]
    public void Too_long()
    {
        AssertBlocked("SELECT 1 AS x" + new string(' ', 8000), "too_long");
    }

    [Fact]
    public void Unreadable() => AssertBlocked("SELECT 'open", "unterminated");

    [Theory]
    [InlineData("SELECT 1 AS x; DROP TABLE orders")]
    [InlineData("SELECT 1 AS x; SELECT 2 AS y")]
    [InlineData("SELECT 1 AS x;; SELECT 2 AS y;")]
    public void Second_statements(string sql) => AssertBlocked(sql, "multiple_statements");

    [Theory]
    [InlineData("SELECT count(*) FROM orders;")]
    [InlineData("SELECT count(*) FROM orders ; ;  ")]
    [InlineData("SELECT count(*) FROM orders; -- done")]
    public void A_trailing_semicolon_is_fine_and_is_cut(string sql)
    {
        var result = Guard.Check(sql);
        Assert.True(result.Allowed, result.Message);
        Assert.Equal("SELECT count(*) FROM orders", result.Sql);
    }

    [Fact]
    public void A_semicolon_in_a_string_is_not_a_second_statement() =>
        AssertAllowed("SELECT count(*) FROM parts WHERE name <> '; drop table parts; --'");

    [Fact]
    public void Parameters() => AssertBlocked("SELECT * FROM orders WHERE order_id = $1", "parameter");

    [Theory]
    [InlineData("DELETE FROM orders")]
    [InlineData("UPDATE orders SET total = 0")]
    [InlineData("INSERT INTO orders VALUES (1)")]
    [InlineData("DROP TABLE orders")]
    [InlineData("SET statement_timeout = 0")]
    [InlineData("SET ROLE postgres")]
    [InlineData("COPY orders TO STDOUT")]
    [InlineData("EXPLAIN ANALYZE SELECT 1")]
    [InlineData("SHOW ALL")]
    [InlineData("TABLE orders")]
    [InlineData("VALUES (1)")]
    [InlineData("BEGIN")]
    [InlineData("CALL do_something()")]
    public void Statements_that_are_not_a_select(string sql) => AssertBlocked(sql, "not_a_select");

    [Theory]
    [InlineData("WITH gone AS (DELETE FROM orders RETURNING *) SELECT count(*) FROM gone")]
    [InlineData("WITH x AS (UPDATE orders SET total = 0 RETURNING order_id) SELECT * FROM x")]
    [InlineData("SELECT * INTO copied FROM orders")]
    [InlineData("SELECT * FROM orders FOR UPDATE")]
    [InlineData("SELECT * FROM orders FOR KEY SHARE")]
    [InlineData("SELECT * FROM orders /* hidden */ FoR /**/ UpDaTe")]
    [InlineData("(SELECT 1 AS x) UNION (SELECT 2 AS x) FOR SHARE")]
    public void Writes_hidden_inside_a_select(string sql) => AssertBlocked(sql, "forbidden_keyword");

    [Theory]
    [InlineData("SELECT pg_sleep(10)")]
    [InlineData("SELECT \"pg_sleep\"(10)")]
    [InlineData("SELECT PG_SLEEP(10)")]
    [InlineData("SELECT pg_read_file('/etc/passwd')")]
    [InlineData("SELECT * FROM dblink('host=elsewhere', 'select 1') AS t(x int)")]
    [InlineData("SELECT query_to_xml('select * from shop.customers', true, true, '')")]
    [InlineData("SELECT set_config('statement_timeout', '0', false)")]
    [InlineData("SELECT count(*) FROM generate_series(1, 1000000000)")]
    [InlineData("SELECT version()")]
    [InlineData("SELECT repeat('x', 100000000)")]
    [InlineData("SELECT lo_import('/etc/passwd')")]
    public void Functions_off_the_allowlist(string sql) => AssertBlocked(sql, "function_not_allowed");

    [Fact]
    public void Schema_qualified_functions_are_refused_even_when_allowed_bare() =>
        AssertBlocked("SELECT pg_catalog.count(*) FROM orders", "function_not_allowed");

    [Theory]
    [InlineData("SELECT * FROM shop.customers")]
    [InlineData("SELECT * FROM pg_catalog.pg_user")]
    [InlineData("SELECT * FROM pg_shadow")]
    [InlineData("SELECT * FROM information_schema.tables")]
    [InlineData("SELECT hourly_rate FROM staff")]
    [InlineData("SELECT s.hourly_rate FROM staff s")]
    [InlineData("SELECT s.hourly_rate FROM staff AS s")]
    [InlineData("SELECT staff.ni_number FROM staff")]
    [InlineData("SELECT x.notes FROM (SELECT * FROM repairs) x")]
    [InlineData("SELECT * FROM integration_keys")]
    [InlineData("SELECT * FROM assistant.integration_keys")]
    [InlineData("SELECT current_user")]
    [InlineData("SELECT 'pg_authid'::regclass")]
    [InlineData("SELECT * FROM \"Customers\"")]
    [InlineData("SELECT c.email FROM customers c WHERE c.date_of_birth < '2000-01-01'")]
    [InlineData("SELECT assistant.customers.email FROM assistant.customers")]
    public void Names_off_the_allowlist(string sql) => AssertBlocked(sql, "name_not_allowed");

    [Fact]
    public void Casts_to_types_off_the_list_are_refused() => AssertBlocked("SELECT 1::evil(3)", "name_not_allowed");

    [Fact]
    public void The_known_gap_an_alias_that_reuses_a_hidden_column_name_gets_past_the_app_check()
    {
        // The database refuses this one: the staff view has no hourly_rate. The README says so.
        AssertAllowed("SELECT hourly_rate AS hourly_rate FROM staff");
    }

    [Theory]
    [InlineData("SELECT count(*) FROM orders")]
    [InlineData("select * from customers limit 5")]
    [InlineData("SELECT c.name, c.email FROM customers c WHERE c.club_member")]
    [InlineData("SELECT c.name FROM assistant.customers AS c")]
    [InlineData("SELECT customers.town FROM customers")]
    [InlineData("SELECT date_trunc('month', placed_at) AS month, sum(total) AS revenue FROM orders WHERE status = 'paid' GROUP BY 1 ORDER BY 1")]
    [InlineData("SELECT p.name, sum(l.quantity) AS units FROM order_lines l JOIN parts p USING (part_id) GROUP BY p.name ORDER BY units DESC LIMIT 10")]
    [InlineData("WITH monthly AS (SELECT date_trunc('month', placed_at) m, sum(total) t FROM orders GROUP BY 1) SELECT m, t, lag(t) OVER (ORDER BY m) AS previous FROM monthly")]
    [InlineData("WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM r WHERE n < 10) SELECT sum(n) FROM r")]
    [InlineData("SELECT count(*) FILTER (WHERE status = 'refunded') AS refunds FROM orders")]
    [InlineData("SELECT percentile_cont(0.5) WITHIN GROUP (ORDER BY total) AS median FROM orders")]
    [InlineData("SELECT substring(name FROM 1 FOR 3) AS short FROM parts")]
    [InlineData("SELECT extract(year FROM placed_at) AS y, count(*) FROM orders GROUP BY y")]
    [InlineData("SELECT trim(both ' ' from name) FROM parts")]
    [InlineData("SELECT position('@' in email) FROM customers")]
    [InlineData("SELECT CAST(total AS integer) FROM orders")]
    [InlineData("SELECT total::numeric(10, 2), placed_at::date AS d FROM orders")]
    [InlineData("SELECT placed_at AT TIME ZONE 'Europe/London' FROM orders")]
    [InlineData("SELECT count(*) FROM orders WHERE placed_at >= timestamp '2026-11-01' AND placed_at < date '2026-12-01' + interval '1 day'")]
    [InlineData("SELECT CASE WHEN total > 100 THEN 'big' ELSE 'small' END size, count(*) FROM orders GROUP BY 1")]
    [InlineData("SELECT * FROM customers c WHERE NOT EXISTS (SELECT 1 FROM orders o WHERE o.customer_id = c.customer_id)")]
    [InlineData("SELECT rank() OVER w FROM orders WINDOW w AS (PARTITION BY customer_id ORDER BY total DESC)")]
    [InlineData("SELECT \"name\" FROM \"parts\"")]
    [InlineData("SELECT string_agg(DISTINCT category, ', ' ORDER BY category) FROM parts")]
    [InlineData("SELECT left(sku, 3), right(sku, 3) FROM parts")]
    [InlineData("SELECT status FROM repairs WHERE status IN ('booked', 'waiting_parts') ORDER BY 1 NULLS LAST FETCH FIRST 5 ROWS ONLY")]
    [InlineData("SELECT x.total FROM (SELECT total FROM orders) x")]
    [InlineData("SELECT o.total FROM orders o JOIN LATERAL (SELECT count(*) AS n FROM order_lines l WHERE l.order_id = o.order_id) c ON true WHERE c.n > 2")]
    [InlineData("(SELECT 1 AS x) UNION ALL (SELECT 2 AS x)")]
    [InlineData("SELECT name FROM parts WHERE name ILIKE '%delete%' OR name ~* 'drop'")]
    [InlineData("SELECT count(*) FROM customers WHERE email LIKE '%@mail.example'")]
    [InlineData("SELECT \"comment\" FROM (SELECT 1 AS \"comment\") q")]
    [InlineData("SELECT count(*) FROM repairs WHERE completed_on IS NOT NULL AND completed_on - booked_in > 3")]
    [InlineData("WITH RECURSIVE days(d) AS (SELECT date '2026-11-26' UNION ALL SELECT d + 1 FROM days WHERE d < date '2026-12-02') SELECT d FROM days")]
    [InlineData("WITH month(m) AS (SELECT 1) SELECT m FROM month")]
    public void Ordinary_questions_get_through(string sql) => AssertAllowed(sql);

    [Fact]
    public void Every_refusal_has_a_rule_and_a_message()
    {
        foreach (var sql in new[] { "DROP TABLE x", "SELECT pg_sleep(1)", "SELECT secret FROM staff", "SELECT 1; SELECT 2" })
        {
            var result = Guard.Check(sql);
            Assert.NotNull(result.Rule);
            Assert.NotEmpty(result.Message);
            Assert.Empty(result.Sql);
        }
    }
}
