using System.Text.Json;

using Npgsql;

using NpgsqlTypes;

namespace Tablegate.Server;

/// <summary>What one tool call did, filled in by the tool and written by the audit filter.</summary>
public sealed class CallRecord
{
    public string Outcome { get; private set; } = "ok";

    public string? Layer { get; private set; }

    public string? Rule { get; private set; }

    public string? Message { get; private set; }

    public int? RowCount { get; private set; }

    public bool? Truncated { get; private set; }

    public void Succeeded(string message, int? rowCount = null, bool? truncated = null)
    {
        Outcome = "ok";
        Message = message;
        RowCount = rowCount;
        Truncated = truncated;
    }

    public void Stopped(string outcome, string? layer, string? rule, string message)
    {
        Outcome = outcome;
        Layer = layer;
        Rule = rule;
        Message = message;
    }
}

public sealed record AuditEntry(
    string Transport,
    string? Client,
    string Tool,
    string? ArgumentsJson,
    string Outcome,
    string? Layer,
    string? Rule,
    string? Message,
    int? RowCount,
    bool? Truncated,
    double DurationMs);

public sealed record AuditRow(long Id, DateTime At, string Transport, string? Client, string Tool, string? Arguments,
    string Outcome, string? Layer, string? Rule, string? Message, int? RowCount, double DurationMs);

/// <summary>tablegate.audit_log: every tool call, appended by tablegate_app, never changed.</summary>
public sealed class AuditLog(AuditDatabase database)
{
    public async Task WriteAsync(AuditEntry entry, CancellationToken cancellationToken = default)
    {
        await using var command = database.Source.CreateCommand("""
            INSERT INTO tablegate.audit_log
                (transport, client, tool, arguments, outcome, layer, rule, message, row_count, truncated, duration_ms)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11)
            """);
        command.Parameters.Add(new NpgsqlParameter { Value = entry.Transport });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)entry.Client ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter { Value = entry.Tool });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)entry.ArgumentsJson ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Jsonb });
        command.Parameters.Add(new NpgsqlParameter { Value = entry.Outcome });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)entry.Layer ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)entry.Rule ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)entry.Message ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)entry.RowCount ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Integer });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)entry.Truncated ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Boolean });
        command.Parameters.Add(new NpgsqlParameter { Value = Math.Round(entry.DurationMs, 2), NpgsqlDbType = NpgsqlDbType.Numeric });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<AuditRow>> LastAsync(int count, CancellationToken cancellationToken = default)
    {
        await using var command = database.Source.CreateCommand("""
            SELECT audit_id, at, transport, client, tool, arguments::text, outcome, layer, rule, message, row_count, duration_ms
            FROM tablegate.audit_log ORDER BY audit_id DESC LIMIT $1
            """);
        command.Parameters.Add(new NpgsqlParameter { Value = count });
        var rows = new List<AuditRow>();
        await using var row = await command.ExecuteReaderAsync(cancellationToken);
        while (await row.ReadAsync(cancellationToken))
        {
            rows.Add(new AuditRow(row.GetInt64(0), row.GetDateTime(1), row.GetString(2), row.IsDBNull(3) ? null : row.GetString(3),
                row.GetString(4), row.IsDBNull(5) ? null : row.GetString(5), row.GetString(6), row.IsDBNull(7) ? null : row.GetString(7),
                row.IsDBNull(8) ? null : row.GetString(8), row.IsDBNull(9) ? null : row.GetString(9),
                row.IsDBNull(10) ? null : row.GetInt32(10), (double)row.GetDecimal(11)));
        }

        rows.Reverse();
        return rows;
    }

    public static string? ArgumentsJson(IDictionary<string, JsonElement>? arguments) =>
        arguments is null ? null : JsonSerializer.Serialize(arguments);
}
