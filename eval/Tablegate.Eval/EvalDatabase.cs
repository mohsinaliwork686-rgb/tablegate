using DotNet.Testcontainers.Builders;

using Npgsql;

using Testcontainers.PostgreSql;

namespace Tablegate.Eval;

/// <summary>
/// A throwaway PostgreSQL in Docker, set up by the same scripts as compose.yaml (db/*.sql, run by the
/// official image's init step), with made-up passwords that exist only for this container.
/// </summary>
public sealed class EvalDatabase : IAsyncDisposable
{
    public const string OwnerPassword = "eval-owner-password-not-secret";
    public const string ReaderPassword = "eval-reader-password-not-secret";
    public const string AppPassword = "eval-app-password-not-secret";

    private readonly PostgreSqlContainer _container;

    private EvalDatabase(PostgreSqlContainer container) => _container = container;

    public string AdminConnectionString => Connection("postgres", OwnerPassword);

    public string ReaderConnectionString => Connection("tablegate_reader", ReaderPassword);

    public string AppConnectionString => Connection("tablegate_app", AppPassword);

    public static IEnumerable<string> Passwords => [OwnerPassword, ReaderPassword, AppPassword];

    public static async Task<EvalDatabase> StartAsync(string namePrefix, CancellationToken cancellationToken = default)
    {
        var container = new PostgreSqlBuilder("postgres:17-alpine")
            .WithName($"{namePrefix}-{Guid.NewGuid().ToString("N")[..8]}")
            .WithDatabase("quillbrook")
            .WithUsername("postgres")
            .WithPassword(OwnerPassword)
            .WithEnvironment("TABLEGATE_READER_PASSWORD", ReaderPassword)
            .WithEnvironment("TABLEGATE_APP_PASSWORD", AppPassword)
            .WithResourceMapping(DirectoryPath.Of(Path.Combine(Repo.Root, "db")), DirectoryPath.Of("/docker-entrypoint-initdb.d/"))
            .Build();
        await container.StartAsync(cancellationToken);
        var database = new EvalDatabase(container);
        await database.WaitForSetupAsync(cancellationToken);
        return database;
    }

    public NpgsqlDataSource Admin() => NpgsqlDataSource.Create(AdminConnectionString);

    public ValueTask DisposeAsync() => _container.DisposeAsync();

    private string Connection(string user, string password) =>
        new NpgsqlConnectionStringBuilder(_container.GetConnectionString())
        {
            Username = user,
            Password = password,
            Database = "quillbrook",
            Pooling = true,
        }.ConnectionString;

    /// <summary>The image restarts PostgreSQL after its init scripts; wait until the roles can log in.</summary>
    private async Task WaitForSetupAsync(CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (true)
        {
            try
            {
                await using var connection = new NpgsqlConnection(AppConnectionString);
                await connection.OpenAsync(cancellationToken);
                await using var command = new NpgsqlCommand("SELECT count(*) FROM tablegate.proposals", connection);
                await command.ExecuteScalarAsync(cancellationToken);
                return;
            }
            catch (Exception) when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(250, cancellationToken);
            }
        }
    }
}

public static class Repo
{
    /// <summary>The repository's root: the folder holding Tablegate.slnx, found by walking up from the build output.</summary>
    public static string Root { get; } = Find();

    private static string Find()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Tablegate.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("Couldn't find the repository root (Tablegate.slnx) above " + AppContext.BaseDirectory);
    }
}

public static class DotnetHost
{
    /// <summary>The dotnet executable running this process, to start tablegate.dll as a child over stdio.</summary>
    public static string Path { get; } = System.IO.Path.GetFullPath(System.IO.Path.Combine(
        System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..",
        OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
}
