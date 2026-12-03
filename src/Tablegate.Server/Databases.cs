using Npgsql;

namespace Tablegate.Server;

/// <summary>Connections as tablegate_reader: the role that can only read the assistant views.</summary>
public sealed class ReaderDatabase(NpgsqlDataSource source) : IAsyncDisposable
{
    public NpgsqlDataSource Source { get; } = source;

    public ValueTask DisposeAsync() => Source.DisposeAsync();
}

/// <summary>Connections as tablegate_app: the role that appends to the audit log and the proposals.</summary>
public sealed class AuditDatabase(NpgsqlDataSource source) : IAsyncDisposable
{
    public NpgsqlDataSource Source { get; } = source;

    public ValueTask DisposeAsync() => Source.DisposeAsync();
}

public static class Databases
{
    public const string RewritingSwitch = "Npgsql.EnableSqlRewriting";

    /// <summary>
    /// With SQL rewriting off, Npgsql sends a command's text to PostgreSQL as one prepared statement,
    /// and PostgreSQL refuses to prepare two statements at once. So "SELECT 1; DROP TABLE x" fails at
    /// the protocol, whatever tablegate's own check made of it. It has to be set before Npgsql is used.
    /// </summary>
    public static void DisableSqlRewriting() => AppContext.SetSwitch(RewritingSwitch, false);

    public static bool SqlRewritingDisabled => AppContext.TryGetSwitch(RewritingSwitch, out var enabled) && !enabled;

    public static ReaderDatabase Reader(string connectionString, TablegateOptions options)
    {
        var builder = new NpgsqlDataSourceBuilder(connectionString);
        builder.ConnectionStringBuilder.ApplicationName = "tablegate";
        builder.ConnectionStringBuilder.MaxPoolSize = Math.Min(builder.ConnectionStringBuilder.MaxPoolSize, 10);

        // The role has these too; setting them for every session as well means a role set up without
        // them still gets them. RESET (and the pool's DISCARD ALL) go back to these, not to nothing.
        builder.ConnectionStringBuilder.Options =
            $"-c default_transaction_read_only=on -c statement_timeout={options.StatementTimeoutMs}";
        return new ReaderDatabase(builder.Build());
    }

    public static AuditDatabase Audit(string connectionString)
    {
        var builder = new NpgsqlDataSourceBuilder(connectionString);
        builder.ConnectionStringBuilder.ApplicationName = "tablegate-audit";
        return new AuditDatabase(builder.Build());
    }

    /// <summary>The passwords in the connection strings, for the redactor.</summary>
    public static IEnumerable<string?> Passwords(params string?[] connectionStrings) =>
        connectionStrings.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => new NpgsqlConnectionStringBuilder(c).Password);
}
