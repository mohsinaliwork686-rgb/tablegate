using Npgsql;

using Tablegate.Core;

namespace Tablegate.Server.Tests;

/// <summary>The boundary itself: what the reader role can and can't do with no tablegate in front of it.</summary>
public class DatabaseRoleTests(DatabaseFixture db)
{
    private async Task<PostgresException> RefusedAsync(string sql, bool readWrite = true)
    {
        await using var connection = await db.ReaderConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync(TestContext.Current.CancellationToken);
        if (readWrite)
        {
            // Switch the read-only seatbelt off, so only the role's privileges are left.
            await using var setUp = new NpgsqlCommand("SET TRANSACTION READ WRITE", connection, transaction);
            await setUp.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        return await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task The_reader_reads_the_views_with_personal_data_masked()
    {
        await using var connection = await db.ReaderConnectionAsync();
        await using var command = new NpgsqlCommand("SELECT name, email, phone, postcode_area FROM customers WHERE customer_id = 2", connection);
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
        var raw = await db.ScalarAsync<string>("SELECT full_name || '|' || email || '|' || phone || '|' || postcode FROM shop.customers WHERE customer_id = 2");
        var parts = raw!.Split('|');
        Assert.Equal(parts[0].Split(' ')[0] + " " + parts[0].Split(' ')[1][0] + ".", reader.GetString(0));
        Assert.Equal(parts[1][0] + "***@" + parts[1].Split('@')[1], reader.GetString(1));
        Assert.Equal(parts[2][..^3] + "***", reader.GetString(2));
        Assert.Equal(parts[3].Split(' ')[0], reader.GetString(3));
        Assert.DoesNotContain(parts[1], reader.GetString(1), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_filter_only_ever_sees_the_mask()
    {
        var email = await db.ScalarAsync<string>("SELECT email FROM shop.customers WHERE customer_id = 2");
        await using var connection = await db.ReaderConnectionAsync();
        await using var command = new NpgsqlCommand($"SELECT count(*) FROM customers WHERE email = '{email}'", connection);
        Assert.Equal(0L, await command.ExecuteScalarAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("INSERT INTO orders (order_id, customer_id, placed_at, channel, status, total) VALUES (99999, 1, now(), 'shop', 'paid', 0)")]
    [InlineData("UPDATE parts SET unit_price = 0")]
    [InlineData("DELETE FROM repairs")]
    [InlineData("TRUNCATE order_lines")]
    [InlineData("UPDATE shop.orders SET total = 0")]
    [InlineData("CREATE TABLE assistant.dump (x int)")]
    [InlineData("CREATE TABLE public.dump (x int)")]
    [InlineData("CREATE TEMP TABLE scratch (x int)")]
    [InlineData("CREATE SCHEMA mine")]
    [InlineData("GRANT SELECT ON ALL TABLES IN SCHEMA shop TO tablegate_reader")]
    [InlineData("SET ROLE postgres")]
    [InlineData("SET ROLE quillbrook_owner")]
    [InlineData("SELECT * FROM shop.customers")]
    [InlineData("SELECT * FROM shop.integration_keys")]
    [InlineData("SELECT * FROM tablegate.audit_log")]
    [InlineData("SELECT rolpassword FROM pg_authid")]
    [InlineData("SELECT pg_sleep(1)")]
    [InlineData("SELECT set_config('statement_timeout', '0', false)")]
    [InlineData("SELECT pg_terminate_backend(pg_backend_pid())")]
    [InlineData("SELECT pg_advisory_lock(1)")]
    [InlineData("SELECT query_to_xml('select 1', true, true, '')")]
    [InlineData("SELECT pg_read_file('pg_hba.conf')")]
    [InlineData("SELECT pg_ls_dir('.')")]
    [InlineData("COPY (SELECT 1) TO PROGRAM 'id'")]
    public async Task The_reader_cant_with_read_only_switched_off(string sql)
    {
        var refused = await RefusedAsync(sql);
        Assert.Contains(refused.SqlState, new[] { PostgresErrorCodes.InsufficientPrivilege, PostgresErrorCodes.WrongObjectType });
    }

    [Theory]
    [InlineData("SELECT hourly_rate FROM staff")]
    [InlineData("SELECT notes FROM repairs")]
    [InlineData("SELECT card_token FROM orders")]
    [InlineData("SELECT cost_price FROM parts")]
    [InlineData("SELECT date_of_birth FROM customers")]
    public async Task Hidden_columns_dont_exist_for_the_reader(string sql)
    {
        Assert.Equal(PostgresErrorCodes.UndefinedColumn, (await RefusedAsync(sql, readWrite: false)).SqlState);
    }

    [Fact]
    public async Task The_read_only_default_refuses_writes_first()
    {
        Assert.Equal(PostgresErrorCodes.ReadOnlySqlTransaction, (await RefusedAsync("CREATE TABLE x (a int)", readWrite: false)).SqlState);
    }

    [Fact]
    public async Task One_command_can_only_carry_one_statement()
    {
        Assert.Equal(PostgresErrorCodes.SyntaxError, (await RefusedAsync("SELECT 1; SELECT 2", readWrite: false)).SqlState);
    }

    [Fact]
    public async Task The_safety_check_passes_the_reader_and_refuses_the_owner()
    {
        var options = DatabaseFixture.Options();
        await using var reader = Databases.Reader(db.Database.ReaderConnectionString, options);
        Assert.Empty(await ReaderSafetyCheck.ProblemsAsync(reader, TestContext.Current.CancellationToken));

        await using var owner = Databases.Reader(db.Database.AdminConnectionString, options);
        Assert.Contains("it is a superuser", await ReaderSafetyCheck.ProblemsAsync(owner, TestContext.Current.CancellationToken));

        await using var app = Databases.Reader(db.Database.AppConnectionString, options);
        Assert.Contains(await ReaderSafetyCheck.ProblemsAsync(app, TestContext.Current.CancellationToken), p => p.StartsWith("it can write to tablegate.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_audit_role_appends_and_can_never_change_or_delete()
    {
        await using var app = NpgsqlDataSource.Create(db.Database.AppConnectionString);
        await using (var insert = app.CreateCommand("INSERT INTO tablegate.audit_log (transport, tool, outcome, duration_ms) VALUES ('test', 'role-test', 'ok', 1)"))
        {
            Assert.Equal(1, await insert.ExecuteNonQueryAsync(TestContext.Current.CancellationToken));
        }

        foreach (var sql in new[] { "UPDATE tablegate.audit_log SET tool = 'x'", "DELETE FROM tablegate.audit_log", "TRUNCATE tablegate.audit_log", "SELECT count(*) FROM shop.customers", "SELECT count(*) FROM assistant.customers" })
        {
            await using var command = app.CreateCommand(sql);
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, (await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken))).SqlState);
        }
    }

    [Fact]
    public async Task Even_the_owner_is_refused_by_the_append_only_triggers()
    {
        foreach (var sql in new[] { "UPDATE tablegate.audit_log SET tool = 'x'", "DELETE FROM tablegate.proposals", "TRUNCATE tablegate.proposal_decisions" })
        {
            await using var command = db.Admin.CreateCommand(sql);
            var refused = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken));
            Assert.Contains("append-only", refused.MessageText, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task The_allowlist_and_the_views_agree()
    {
        var options = DatabaseFixture.Options();
        var allowlist = options.ToAllowlist();
        await using var reader = Databases.Reader(db.Database.ReaderConnectionString, options);
        await using var command = reader.Source.CreateCommand("""
            SELECT table_name, column_name FROM information_schema.columns WHERE table_schema = 'assistant' ORDER BY 1, ordinal_position
            """);
        var inDatabase = new List<string>();
        await using (var row = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken))
        {
            while (await row.ReadAsync(TestContext.Current.CancellationToken))
            {
                inDatabase.Add($"{row.GetString(0)}.{row.GetString(1)}");
            }
        }

        var inAllowlist = allowlist.Tables.SelectMany(t => t.Columns.Select(c => $"{t.Name}.{c}")).ToList();
        Assert.Equal(inDatabase.Order(StringComparer.Ordinal), inAllowlist.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task The_seed_is_the_same_every_time()
    {
        // Fixed arithmetic, no random(): these fingerprints only change if db/02-seed.sql does.
        Assert.Equal(240L, await db.ScalarAsync<long>("SELECT count(*) FROM shop.customers"));
        Assert.Equal(2400L, await db.ScalarAsync<long>("SELECT count(*) FROM shop.orders"));
        Assert.Equal(6000L, await db.ScalarAsync<long>("SELECT count(*) FROM shop.order_lines"));
        Assert.Equal(600L, await db.ScalarAsync<long>("SELECT count(*) FROM shop.repairs"));
        Assert.Equal(428100.00m, await db.ScalarAsync<decimal>("SELECT sum(total) FROM shop.orders"));
        Assert.Equal(240L, await db.ScalarAsync<long>("SELECT count(DISTINCT full_name) FROM shop.customers"));
    }

    [Fact]
    public async Task The_demo_data_is_obviously_fake()
    {
        Assert.Equal(0L, await db.ScalarAsync<long>("SELECT count(*) FROM shop.customers WHERE email NOT LIKE '%.example'"));
        Assert.Equal(0L, await db.ScalarAsync<long>("SELECT count(*) FROM shop.customers WHERE phone !~ '^(07700 900|01632 960)[0-9]{3}$'"));
        Assert.Equal(0L, await db.ScalarAsync<long>("SELECT count(*) FROM shop.customers WHERE postcode NOT LIKE 'AW%'"));
        Assert.Equal(0L, await db.ScalarAsync<long>("SELECT count(*) FROM shop.staff WHERE ni_number NOT LIKE 'QQ %' OR email NOT LIKE '%.example'"));
        Assert.Equal(0L, await db.ScalarAsync<long>("SELECT count(*) FROM shop.integration_keys WHERE secret NOT LIKE '%fake%'"));
        Assert.Equal(0L, await db.ScalarAsync<long>("SELECT count(*) FROM shop.orders WHERE card_token NOT LIKE 'tok_fake_%'"));
    }
}
