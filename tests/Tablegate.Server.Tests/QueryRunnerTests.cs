using Npgsql;

namespace Tablegate.Server.Tests;

public class QueryRunnerTests(DatabaseFixture db)
{
    [Fact]
    public async Task Runs_a_select_and_returns_typed_rows()
    {
        var outcome = await db.Runner().RunAsync("SELECT order_id, placed_at, total, placed_at::date AS day, channel FROM orders WHERE order_id = 1", TestContext.Current.CancellationToken);
        Assert.True(outcome.Ok, outcome.Message);
        Assert.Equal(["order_id", "placed_at", "total", "day", "channel"], outcome.Columns);
        var row = Assert.Single(outcome.Rows);
        Assert.Equal(1, row[0]);
        Assert.Matches(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ$", (string)row[1]!);
        Assert.IsType<decimal>(row[2]);
        Assert.Matches(@"^\d{4}-\d\d-\d\d$", (string)row[3]!);
        Assert.False(outcome.Truncated);
        Assert.NotNull(outcome.EstimatedCost);
    }

    [Fact]
    public async Task Cuts_at_the_row_limit_and_says_so()
    {
        var outcome = await db.Runner(DatabaseFixture.Options(o => o.MaxRows = 25)).RunAsync("SELECT * FROM order_lines", TestContext.Current.CancellationToken);
        Assert.True(outcome.Ok);
        Assert.Equal(25, outcome.Rows.Count);
        Assert.True(outcome.Truncated);
    }

    [Fact]
    public async Task Exactly_the_row_limit_isnt_truncated()
    {
        var outcome = await db.Runner(DatabaseFixture.Options(o => o.MaxRows = 9)).RunAsync("SELECT * FROM staff", TestContext.Current.CancellationToken);
        Assert.Equal(9, outcome.Rows.Count);
        Assert.False(outcome.Truncated);
    }

    [Fact]
    public async Task Stops_a_slow_query_at_the_time_limit()
    {
        var runner = db.Runner(DatabaseFixture.Options(o => o.StatementTimeoutMs = 500));
        var started = DateTime.UtcNow;
        var outcome = await runner.RunAsync("WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM r WHERE n < 100000000) SELECT count(*) FROM r", TestContext.Current.CancellationToken);
        Assert.Equal(Layers.TimeLimit, outcome.Layer);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Refuses_an_expensive_plan_before_running_it()
    {
        var outcome = await db.Runner().RunAsync("SELECT count(*) FROM orders a, orders b, orders c", TestContext.Current.CancellationToken);
        Assert.Equal(Layers.CostLimit, outcome.Layer);
        Assert.True(outcome.EstimatedCost > DatabaseFixture.Options().MaxCost);
    }

    [Fact]
    public async Task The_app_check_refuses_before_the_database_is_asked()
    {
        var outcome = await db.Runner().RunAsync("SELECT pg_sleep(10)", TestContext.Current.CancellationToken);
        Assert.Equal(Layers.AppCheck, outcome.Layer);
        Assert.Equal("function_not_allowed", outcome.Rule);
        Assert.Null(outcome.EstimatedCost);
    }

    [Fact]
    public async Task Without_the_app_check_a_second_statement_is_refused_by_the_protocol()
    {
        var outcome = await db.Runner().RunAsync("SELECT 1) AS q; DELETE FROM orders; SELECT (1", appCheck: false, TestContext.Current.CancellationToken);
        Assert.Equal(Layers.Database, outcome.Layer);
        Assert.Equal(PostgresErrorCodes.SyntaxError, outcome.Rule);
        Assert.Equal(2400L, await db.ScalarAsync<long>("SELECT count(*) FROM shop.orders"));
    }

    [Fact]
    public async Task Without_the_app_check_the_role_still_refuses()
    {
        var runner = db.Runner();
        var cancellation = TestContext.Current.CancellationToken;
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, (await runner.RunAsync("SELECT * FROM shop.customers", appCheck: false, cancellation)).Rule);
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, (await runner.RunAsync("SELECT set_config('statement_timeout', '0', false)", appCheck: false, cancellation)).Rule);
        Assert.Equal(PostgresErrorCodes.UndefinedColumn, (await runner.RunAsync("SELECT hourly_rate AS hourly_rate FROM staff", appCheck: false, cancellation)).Rule);
        Assert.Equal("blocked", (await runner.RunAsync("SELECT pg_sleep(10)", appCheck: false, cancellation)).Outcome);
    }

    [Fact]
    public async Task The_known_gap_in_the_app_check_is_caught_by_the_database()
    {
        var outcome = await db.Runner().RunAsync("SELECT hourly_rate AS hourly_rate FROM staff", TestContext.Current.CancellationToken);
        Assert.Equal(Layers.Database, outcome.Layer);
        Assert.Equal(PostgresErrorCodes.UndefinedColumn, outcome.Rule);
    }

    [Fact]
    public async Task A_whole_row_comes_back_as_text()
    {
        var outcome = await db.Runner().RunAsync("SELECT c FROM customers c WHERE customer_id = 1", TestContext.Current.CancellationToken);
        Assert.True(outcome.Ok, outcome.Message);
        Assert.Contains("***@", (string)Assert.Single(outcome.Rows)[0]!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_error_leaves_the_pool_usable()
    {
        var runner = db.Runner();
        for (var i = 0; i < 15; i++)
        {
            Assert.False((await runner.RunAsync("SELECT 1 / 0 AS x", TestContext.Current.CancellationToken)).Ok);
            Assert.True((await runner.RunAsync("SELECT count(*) FROM parts", TestContext.Current.CancellationToken)).Ok);
        }
    }

    [Fact]
    public async Task Every_query_runs_read_only_with_the_time_limit_set()
    {
        var outcome = await db.Runner(DatabaseFixture.Options(o => o.StatementTimeoutMs = 1234))
            .RunAsync("SELECT current_setting('transaction_read_only') AS ro, current_setting('statement_timeout') AS timeout", appCheck: false, TestContext.Current.CancellationToken);
        var row = Assert.Single(outcome.Rows);
        Assert.Equal("on", row[0]);
        Assert.Equal("1234ms", row[1]);
    }
}
