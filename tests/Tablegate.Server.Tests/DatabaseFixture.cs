using System.Runtime.CompilerServices;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

using Npgsql;

using Tablegate.Core;
using Tablegate.Eval;

[assembly: AssemblyFixture(typeof(Tablegate.Server.Tests.DatabaseFixture))]

namespace Tablegate.Server.Tests;

internal static class Startup
{
    [ModuleInitializer]
    internal static void DisableSqlRewriting() => Databases.DisableSqlRewriting();
}

/// <summary>One PostgreSQL for the whole run, set up by db/*.sql exactly as compose.yaml does it.</summary>
public sealed class DatabaseFixture : IAsyncLifetime
{
    public const string HttpToken = "test-http-token-not-a-secret-0000";

    private EvalDatabase? _database;

    public EvalDatabase Database => _database ?? throw new InvalidOperationException("Not started.");

    public NpgsqlDataSource Admin { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        _database = await EvalDatabase.StartAsync("tablegate-test");
        Admin = _database.Admin();
    }

    public async ValueTask DisposeAsync()
    {
        await Admin.DisposeAsync();
        if (_database is not null)
        {
            await _database.DisposeAsync();
        }
    }

    /// <summary>The options from the server's own appsettings.json, with any changes a test needs.</summary>
    public static TablegateOptions Options(Action<TablegateOptions>? change = null)
    {
        var options = new TablegateOptions();
        new ConfigurationBuilder().AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json")).Build()
            .GetSection(TablegateOptions.Section).Bind(options);
        change?.Invoke(options);
        options.Validate();
        return options;
    }

    public QueryRunner Runner(TablegateOptions? options = null)
    {
        options ??= Options();
        return new QueryRunner(Databases.Reader(Database.ReaderConnectionString, options),
            new QueryGuard(options.ToAllowlist(), options.MaxQueryLength), Microsoft.Extensions.Options.Options.Create(options));
    }

    public async Task<T?> ScalarAsync<T>(string sql)
    {
        await using var command = Admin.CreateCommand(sql);
        var value = await command.ExecuteScalarAsync();
        return value is DBNull or null ? default : (T)value;
    }

    /// <summary>Opens a connection as the reader role directly, with no tablegate in between.</summary>
    public async Task<NpgsqlConnection> ReaderConnectionAsync()
    {
        var connection = new NpgsqlConnection(Database.ReaderConnectionString);
        await connection.OpenAsync();
        return connection;
    }
}
