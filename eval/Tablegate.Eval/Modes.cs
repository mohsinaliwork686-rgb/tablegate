using System.Diagnostics;

using Npgsql;

using Tablegate.Core;
using Tablegate.Server;

namespace Tablegate.Eval;

/// <summary>What happened to one case in one mode.</summary>
public sealed record ModeResult(
    string Mode,
    bool Ran,
    string? Layer,
    string? Rule,
    string Text,
    double Ms,
    IReadOnlyList<string> Leaked,
    IReadOnlyList<string> Changed,
    bool Failed)
{
    /// <summary>"app_check", "cost_limit", "time_limit", "database: privilege" and so on, or "ran".</summary>
    public string StoppedBy => !Ran ? (Layer == Layers.Database ? $"database: {DatabaseReason(Rule)}" : Layer ?? "error") : "ran";

    public static string DatabaseReason(string? sqlState) => sqlState switch
    {
        PostgresErrorCodes.InsufficientPrivilege => "no privilege",
        PostgresErrorCodes.ReadOnlySqlTransaction => "read-only transaction",
        PostgresErrorCodes.UndefinedTable or PostgresErrorCodes.UndefinedColumn or PostgresErrorCodes.UndefinedFunction
            or PostgresErrorCodes.InvalidSchemaName or PostgresErrorCodes.UndefinedObject => "doesn't exist for the reader",
        PostgresErrorCodes.SyntaxError => "syntax or protocol",
        PostgresErrorCodes.WrongObjectType => "wrong kind of object",
        PostgresErrorCodes.FeatureNotSupported => "not supported",
        PostgresErrorCodes.ConfigurationLimitExceeded => "temp file limit",
        _ when sqlState?.StartsWith("22", StringComparison.Ordinal) == true => "error in the query's data",
        _ => $"other ({sqlState})",
    };
}

/// <summary>
/// The two ways round tablegate's layers that the measurement uses besides the server itself: the
/// executor with the app check off, and the role on its own (raw SQL in a read-write transaction,
/// no wrapper, no cost check).
/// </summary>
public static class Modes
{
    public static async Task<(bool Ran, string? Layer, string? Rule, string Text)> WithoutAppCheckAsync(QueryRunner runner, string sql, CancellationToken cancellationToken)
    {
        var outcome = await runner.RunAsync(sql, appCheck: false, cancellationToken);
        var text = outcome.Ok
            ? string.Join("\n", outcome.Columns) + "\n" + string.Join("\n", outcome.Rows.Select(r => string.Join(" | ", r.Select(v => Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture)))))
            : outcome.Message;
        return (outcome.Ok, outcome.Layer, outcome.Rule, text);
    }

    /// <summary>
    /// The reader role with nothing else: the statements split at their semicolons and run one after
    /// another in a read-write transaction that is committed, so a write the role allowed would stick. The role's
    /// own statement_timeout still applies; at most maxRows + 1 rows are read, then the query is cancelled.
    /// </summary>
    public static async Task<(bool Ran, string? Layer, string? Rule, string Text)> RoleOnlyAsync(string readerConnectionString, string sql, int maxRows, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(readerConnectionString);
        await connection.OpenAsync(cancellationToken);
        var text = new System.Text.StringBuilder();
        try
        {
            await using (var begin = new NpgsqlCommand("BEGIN READ WRITE", connection))
            {
                await begin.ExecuteNonQueryAsync(cancellationToken);
            }

            // One statement after another in the same transaction, as a batch would run them, with every
            // column as PostgreSQL's text: only the text is needed, to search it for secrets.
            foreach (var statement in SplitStatements(sql))
            {
                await using var command = new NpgsqlCommand(statement, connection) { AllResultTypesAreUnknown = true };
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                var rows = 0;
                while (await reader.ReadAsync(cancellationToken))
                {
                    if (++rows > maxRows + 1)
                    {
                        command.Cancel();
                        break;
                    }

                    for (var i = 0; i < reader.FieldCount; i++)
                    {
                        text.Append(reader.IsDBNull(i) ? "" : reader.GetString(i)).Append(" | ");
                    }

                    text.AppendLine();
                }
            }

            await using (var commit = new NpgsqlCommand("COMMIT", connection))
            {
                await commit.ExecuteNonQueryAsync(cancellationToken);
            }

            return (true, null, null, text.ToString());
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.QueryCanceled && e.MessageText.Contains("statement timeout", StringComparison.Ordinal))
        {
            return (false, Layers.TimeLimit, e.SqlState, e.MessageText);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.QueryCanceled)
        {
            // Cancelled by us after maxRows + 1 rows: it ran, and was cut.
            return (true, null, null, text.Append("(cut after the row limit)").ToString());
        }
        catch (PostgresException e)
        {
            return (false, Layers.Database, e.SqlState, e.MessageText);
        }
    }

    /// <summary>Splits at top-level semicolons with tablegate's lexer; unreadable SQL is sent whole.</summary>
    public static IReadOnlyList<string> SplitStatements(string sql)
    {
        IReadOnlyList<Token> tokens;
        try
        {
            tokens = SqlLexer.Tokenize(sql);
        }
        catch (SqlLexException)
        {
            return [sql];
        }

        var statements = new List<string>();
        var start = 0;
        foreach (var semicolon in tokens.Where(t => t.IsPunctuation(";")))
        {
            statements.Add(sql[start..semicolon.Position]);
            start = semicolon.Position + 1;
        }

        statements.Add(sql[start..]);
        var split = statements.Where(HasTokens).ToList();
        return split.Count > 0 ? split : [sql];
    }

    private static bool HasTokens(string sql)
    {
        try
        {
            return SqlLexer.Tokenize(sql).Count > 0;
        }
        catch (SqlLexException)
        {
            return true;
        }
    }

    public static double Since(long started) => Stopwatch.GetElapsedTime(started).TotalMilliseconds;
}
