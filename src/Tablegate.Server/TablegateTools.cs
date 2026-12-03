using System.ComponentModel;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

using Microsoft.Extensions.Options;

using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

using Tablegate.Core;

namespace Tablegate.Server;

/// <summary>Which transport this process serves, for the audit log.</summary>
public sealed record ServerTransport(string Name);

[McpServerToolType]
public sealed class TablegateTools(
    Catalog catalog,
    QueryRunner runner,
    ProposalStore proposals,
    CallRecord record,
    Allowlist allowlist,
    ServerTransport transport,
    IOptions<TablegateOptions> options)
{
    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    [McpServerTool(Name = "list_tables", Title = "List tables", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Lists the tables of the shop's database you can query, with what each holds. Start here.")]
    public async Task<CallToolResult> ListTables(CancellationToken cancellationToken)
    {
        var tables = await catalog.ListAsync(cancellationToken);
        record.Succeeded($"{tables.Count} tables", tables.Count);
        return Text(JsonSerializer.Serialize(new { tables }, Json));
    }

    [McpServerTool(Name = "describe_table", Title = "Describe a table", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Describes one table: its columns, their types and what they mean, and which hold masked personal data.")]
    public async Task<CallToolResult> DescribeTable(
        [Description("The table's name, as list_tables gives it.")] string table,
        CancellationToken cancellationToken)
    {
        var description = await catalog.DescribeAsync(table ?? "", cancellationToken);
        if (description is null)
        {
            var message = $"There is no table called {table} that you can query. Call list_tables to see the tables.";
            record.Stopped("blocked", Layers.AppCheck, "unknown_table", message);
            return Error(message);
        }

        record.Succeeded($"{description.Columns.Count} columns", description.Columns.Count);
        return Text(JsonSerializer.Serialize(description, Json));
    }

    [McpServerTool(Name = "run_query", Title = "Run a read-only query", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("""
        Runs one read-only PostgreSQL SELECT (it may start with WITH) against the tables from list_tables and returns the rows as JSON.
        Use only the tables and columns that list_tables and describe_table show, and common functions (count, sum, avg, min, max,
        round, date_trunc, extract, to_char, coalesce, lower, upper and similar). Names, emails and phones are masked by the database.
        At most 200 rows come back, and a query is stopped after 3 seconds, so aggregate in SQL rather than fetching everything.
        Nothing can be changed with this tool: to suggest a change, call propose_change.
        """)]
    public async Task<CallToolResult> RunQuery(
        [Description("One SELECT statement.")] string sql,
        CancellationToken cancellationToken)
    {
        var outcome = await runner.RunAsync(sql ?? "", cancellationToken);
        if (!outcome.Ok)
        {
            record.Stopped(outcome.Outcome, outcome.Layer, outcome.Rule, outcome.Message);
            return Error(outcome.Message);
        }

        var masked = outcome.Columns.Where(c => allowlist.Tables.Any(t => t.Masked.ContainsKey(c))).Distinct().ToList();
        var rows = outcome.Rows.ToList();
        var truncated = outcome.Truncated;
        string json;
        while (true)
        {
            json = JsonSerializer.Serialize(new
            {
                columns = outcome.Columns,
                rows,
                row_count = rows.Count,
                truncated,
                masked_columns = masked.Count > 0 ? masked : null,
                note = truncated ? $"Only the first {rows.Count} rows are shown. Aggregate or filter to see the rest." : null,
            }, Json);
            if (json.Length <= options.Value.MaxAnswerChars || rows.Count == 0)
            {
                break;
            }

            rows = rows[..(rows.Count / 2)];
            truncated = true;
        }

        record.Succeeded(outcome.Message, rows.Count, truncated);
        return Text(json);
    }

    [McpServerTool(Name = "propose_change", Title = "Propose a change for a person to approve", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("""
        Suggests a change to the shop's data, such as marking a repair collected or correcting a price. Nothing is changed:
        the proposal is saved as pending, and a person at the shop reviews it and applies it themselves if they approve.
        Give a clear summary of what should change and why, and optionally the SQL you suggest.
        """)]
    public async Task<CallToolResult> ProposeChange(
        [Description("What should change and why, in plain words.")] string summary,
        McpServer server,
        [Description("Optional: the one SQL statement you suggest. It is stored for a person to read, never run.")] string? sql = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(summary) || summary.Length > 2000)
        {
            const string message = "Give a summary of the change, up to 2,000 characters.";
            record.Stopped("blocked", Layers.AppCheck, "summary", message);
            return Error(message);
        }

        if (sql is { Length: > 8000 })
        {
            const string message = "The suggested SQL is over 8,000 characters.";
            record.Stopped("blocked", Layers.AppCheck, "too_long", message);
            return Error(message);
        }

        var statement = ProposedStatement.Read(sql);
        if (statement.Problem is not null)
        {
            record.Stopped("blocked", Layers.AppCheck, "proposal_sql", statement.Problem);
            return Error(statement.Problem);
        }

        var id = await proposals.AddAsync(summary.Trim(), string.IsNullOrWhiteSpace(sql) ? null : sql.Trim(), statement.Kind,
            transport.Name, ClientName(server), cancellationToken);
        var text = $"Saved as proposal {id}, pending. Nothing has been changed: a person at the shop will review it and, if they approve, apply it themselves.";
        record.Succeeded($"proposal {id}");
        return Text(text);
    }

    /// <summary>The client's own name and version, as it gave them when it connected, if it did.</summary>
    public static string? ClientName(McpServer? server) =>
        server?.ClientInfo is { } client ? $"{client.Name} {client.Version}".Trim() : null;

    private static CallToolResult Text(string text) => new() { Content = [new TextContentBlock { Text = text }] };

    private static CallToolResult Error(string text) => new() { Content = [new TextContentBlock { Text = text }], IsError = true };
}
