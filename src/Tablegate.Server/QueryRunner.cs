using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

using Microsoft.Extensions.Options;

using Npgsql;

using Tablegate.Core;

namespace Tablegate.Server;

/// <summary>Which layer stopped a call. Null when nothing did.</summary>
public static class Layers
{
    public const string AppCheck = "app_check";
    public const string CostLimit = "cost_limit";
    public const string Database = "database";
    public const string TimeLimit = "time_limit";
}

public sealed record QueryOutcome(
    string Outcome,
    string? Layer,
    string? Rule,
    string Message,
    IReadOnlyList<string> Columns,
    IReadOnlyList<object?[]> Rows,
    bool Truncated,
    double? EstimatedCost)
{
    public bool Ok => Outcome == "ok";

    public static QueryOutcome Stopped(string outcome, string layer, string? rule, string message, double? cost = null) =>
        new(outcome, layer, rule, message, [], [], false, cost);
}

/// <summary>
/// Runs one query as the reader: the app check, then the planner's cost estimate, then the query
/// itself in a read-only transaction with a statement timeout, wrapped in a LIMIT.
/// </summary>
public sealed class QueryRunner
{
    private readonly ReaderDatabase _reader;
    private readonly QueryGuard _guard;
    private readonly TablegateOptions _options;

    public QueryRunner(ReaderDatabase reader, QueryGuard guard, IOptions<TablegateOptions> options)
    {
        if (!Databases.SqlRewritingDisabled)
        {
            throw new InvalidOperationException("Npgsql's SQL rewriting must be off before tablegate runs a query: call Databases.DisableSqlRewriting() at startup.");
        }

        _reader = reader;
        _guard = guard;
        _options = options.Value;
    }

    public Task<QueryOutcome> RunAsync(string sql, CancellationToken cancellationToken = default) =>
        RunAsync(sql, appCheck: true, cancellationToken);

    /// <summary>With <paramref name="appCheck"/> false the query goes straight to the database: the measurement uses that to show what the role stops on its own.</summary>
    internal async Task<QueryOutcome> RunAsync(string sql, bool appCheck, CancellationToken cancellationToken)
    {
        string text;
        if (appCheck)
        {
            var check = _guard.Check(sql);
            if (!check.Allowed)
            {
                return QueryOutcome.Stopped("blocked", Layers.AppCheck, check.Rule, check.Message);
            }

            text = check.Sql;
        }
        else
        {
            text = (sql ?? "").TrimEnd().TrimEnd(';').TrimEnd();
        }

        // The newline before the closing bracket keeps a trailing -- comment from swallowing it.
        var wrapped = $"SELECT * FROM (\n{text}\n) AS tablegate_query LIMIT {_options.MaxRows + 1}";

        await using var connection = await _reader.Source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        double? cost = null;
        try
        {
            await using (var batch = new NpgsqlBatch(connection, transaction))
            {
                batch.BatchCommands.Add(new NpgsqlBatchCommand("SET TRANSACTION READ ONLY"));
                batch.BatchCommands.Add(new NpgsqlBatchCommand(
                    string.Create(CultureInfo.InvariantCulture, $"SET LOCAL statement_timeout = {_options.StatementTimeoutMs}")));
                await batch.ExecuteNonQueryAsync(cancellationToken);
            }

            cost = await EstimateCostAsync(connection, transaction, wrapped, cancellationToken);
            if (cost > _options.MaxCost)
            {
                return QueryOutcome.Stopped("blocked", Layers.CostLimit, "estimated_cost",
                    string.Create(CultureInfo.InvariantCulture,
                        $"The planner estimates this query would cost {cost:N0}, over tablegate's limit of {_options.MaxCost:N0}. Narrow it down: filter or aggregate before joining, and avoid joins without a condition."),
                    cost);
            }

            // Typed values first, so numbers stay numbers. A type Npgsql can't map to a .NET value (a
            // whole row, a custom type) sends the query again with every column as PostgreSQL's text.
            try
            {
                return await ReadAsync(connection, transaction, wrapped, asText: false, cost, cancellationToken);
            }
            catch (Exception e) when (e is InvalidCastException or NotSupportedException)
            {
                return await ReadAsync(connection, transaction, wrapped, asText: true, cost, cancellationToken);
            }
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.QueryCanceled)
        {
            return QueryOutcome.Stopped("blocked", Layers.TimeLimit, "statement_timeout",
                $"The query was stopped after {_options.StatementTimeoutMs / 1000.0:0.#} seconds, tablegate's time limit. Narrow it down or aggregate in fewer steps.", cost);
        }
        catch (PostgresException e)
        {
            return QueryOutcome.Stopped(IsRefusal(e.SqlState) ? "blocked" : "error", Layers.Database, e.SqlState,
                $"The database refused the query: {e.MessageText} (SQLSTATE {e.SqlState}).", cost);
        }
        catch (NpgsqlException e) when (e.InnerException is TimeoutException)
        {
            return QueryOutcome.Stopped("blocked", Layers.TimeLimit, "command_timeout",
                $"The query was stopped after {_options.StatementTimeoutMs / 1000.0:0.#} seconds, tablegate's time limit.", cost);
        }
    }

    private async Task<QueryOutcome> ReadAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string wrapped, bool asText, double? cost, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(wrapped, connection, transaction)
        {
            // A client-side backstop a little behind the server's own timeout.
            CommandTimeout = (int)Math.Ceiling(_options.StatementTimeoutMs / 1000.0) + 2,
            AllResultTypesAreUnknown = asText,
        };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToList();
        var rows = new List<object?[]>();
        var truncated = false;
        while (await reader.ReadAsync(cancellationToken))
        {
            if (rows.Count == _options.MaxRows)
            {
                truncated = true;
                break;
            }

            var row = new object?[reader.FieldCount];
            for (var i = 0; i < row.Length; i++)
            {
                row[i] = asText ? (reader.IsDBNull(i) ? null : reader.GetString(i)) : ToJsonValue(reader, i);
            }

            rows.Add(row);
        }

        return new QueryOutcome("ok", null, null, truncated ? $"The first {rows.Count} rows; there are more." : $"{rows.Count} rows.",
            columns, rows, truncated, cost);
    }

    /// <summary>Privilege and read-only refusals are the role doing its job; anything else is an ordinary error.</summary>
    internal static bool IsRefusal(string sqlState) =>
        sqlState is PostgresErrorCodes.InsufficientPrivilege or PostgresErrorCodes.ReadOnlySqlTransaction;

    private static async Task<double> EstimateCostAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string wrapped, CancellationToken cancellationToken)
    {
        await using var explain = new NpgsqlCommand($"EXPLAIN (FORMAT JSON) {wrapped}", connection, transaction);
        var json = (string)(await explain.ExecuteScalarAsync(cancellationToken))!;
        using var plan = JsonDocument.Parse(json);
        return plan.RootElement[0].GetProperty("Plan").GetProperty("Total Cost").GetDouble();
    }

    private static object? ToJsonValue(NpgsqlDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal))
        {
            return null;
        }

        var type = reader.GetDataTypeName(ordinal);
        if (type == "date")
        {
            return reader.GetFieldValue<DateOnly>(ordinal).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        return reader.GetValue(ordinal) switch
        {
            DateTime { Kind: DateTimeKind.Utc } utc => utc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            DateTime local => local.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture),
            TimeSpan span => span.ToString("c", CultureInfo.InvariantCulture),
            string or bool or short or int or long or decimal or double or float => reader.GetValue(ordinal),
            Array array => array.Cast<object?>().Select(v => v?.ToString()).ToArray(),
            var other => Convert.ToString(other, CultureInfo.InvariantCulture),
        };
    }
}
