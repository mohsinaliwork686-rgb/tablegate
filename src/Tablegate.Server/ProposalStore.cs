using Npgsql;

namespace Tablegate.Server;

public sealed record Proposal(long Id, DateTime At, string Summary, string? Sql, string? StatementKind, string Transport, string? Client,
    string? Decision, string? DecidedBy, DateTime? DecidedAt, string? Note)
{
    public string Status => Decision ?? "pending";
}

/// <summary>
/// tablegate.proposals and their decisions, both append-only. A proposal's SQL is stored as text and
/// never sent to the database as a statement: tablegate has no connection that could run it.
/// </summary>
public sealed class ProposalStore(AuditDatabase database)
{
    private const string SelectSql = """
        SELECT p.proposal_id, p.at, p.summary, p.sql, p.statement_kind, p.transport, p.client,
               d.decision, d.decided_by, d.at, d.note
        FROM tablegate.proposals p
        LEFT JOIN tablegate.proposal_decisions d USING (proposal_id)
        """;

    public async Task<long> AddAsync(string summary, string? sql, string? statementKind, string transport, string? client, CancellationToken cancellationToken = default)
    {
        await using var command = database.Source.CreateCommand("""
            INSERT INTO tablegate.proposals (summary, sql, statement_kind, transport, client)
            VALUES ($1, $2, $3, $4, $5) RETURNING proposal_id
            """);
        command.Parameters.Add(new NpgsqlParameter { Value = summary });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)sql ?? DBNull.Value, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)statementKind ?? DBNull.Value, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter { Value = transport });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)client ?? DBNull.Value, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text });
        return (long)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task<IReadOnlyList<Proposal>> ListAsync(bool includeDecided, CancellationToken cancellationToken = default)
    {
        await using var command = database.Source.CreateCommand(
            SelectSql + (includeDecided ? "" : " WHERE d.proposal_id IS NULL") + " ORDER BY p.proposal_id");
        return await ReadAsync(command, cancellationToken);
    }

    public async Task<Proposal?> GetAsync(long id, CancellationToken cancellationToken = default)
    {
        await using var command = database.Source.CreateCommand(SelectSql + " WHERE p.proposal_id = $1");
        command.Parameters.Add(new NpgsqlParameter { Value = id });
        return (await ReadAsync(command, cancellationToken)).SingleOrDefault();
    }

    /// <summary>Records a decision. False when the proposal had already been decided: decisions are made once.</summary>
    public async Task<bool> DecideAsync(long id, bool approve, string decidedBy, string? note, CancellationToken cancellationToken = default)
    {
        await using var command = database.Source.CreateCommand("""
            INSERT INTO tablegate.proposal_decisions (proposal_id, decision, decided_by, note)
            VALUES ($1, $2, $3, $4) ON CONFLICT (proposal_id) DO NOTHING
            """);
        command.Parameters.Add(new NpgsqlParameter { Value = id });
        command.Parameters.Add(new NpgsqlParameter { Value = approve ? "approved" : "rejected" });
        command.Parameters.Add(new NpgsqlParameter { Value = decidedBy });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)note ?? DBNull.Value, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text });
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    private static async Task<IReadOnlyList<Proposal>> ReadAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        var proposals = new List<Proposal>();
        await using var row = await command.ExecuteReaderAsync(cancellationToken);
        while (await row.ReadAsync(cancellationToken))
        {
            proposals.Add(new Proposal(row.GetInt64(0), row.GetDateTime(1), row.GetString(2), Text(row, 3), Text(row, 4), row.GetString(5), Text(row, 6),
                Text(row, 7), Text(row, 8), row.IsDBNull(9) ? null : row.GetDateTime(9), Text(row, 10)));
        }

        return proposals;
    }

    private static string? Text(NpgsqlDataReader row, int ordinal) => row.IsDBNull(ordinal) ? null : row.GetString(ordinal);
}
