using System.Reflection;

using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

using Tablegate.Core;

namespace Tablegate.Server;

public static class Entry
{
    public const string Usage = """
        usage: tablegate stdio                      serve MCP over standard input and output (Claude Desktop, Claude Code)
               tablegate http                       serve MCP over HTTP at /mcp, behind Tablegate:HttpToken
               tablegate proposals [list|show|approve|reject] ...
               tablegate audit [--last N]           the latest audit log entries
               tablegate check "<sql>"              what the app check makes of a query, without running it
        """;

    public const string Instructions = """
        tablegate gives read-only access to a company's database. Call list_tables first, then describe_table for the
        columns you need, then run_query with one SELECT. Personal data (names, emails, phones) is masked by the database,
        so don't try to unmask it. Nothing can be changed directly: to suggest a change, call propose_change, and a person
        will review it. If a query is refused, the message says why and how to fix it.
        """;

    public static string Version =>
        typeof(Entry).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";

    public static async Task<int> RunAsync(string[] args)
    {
        try
        {
            switch (args.FirstOrDefault())
            {
                case "stdio":
                    await RunStdioAsync(args[1..]);
                    return 0;
                case "http":
                    var app = BuildHttp(args[1..]);
                    await Setup.EnsureReaderIsReadOnlyAsync(app.Services);
                    await app.RunAsync();
                    return 0;
                case "proposals":
                    await using (var services = CliServices(args))
                    {
                        return await Cli.ProposalsAsync(args, services.GetRequiredService<ProposalStore>(), Console.Out);
                    }

                case "audit":
                    await using (var services = CliServices(args))
                    {
                        return await Cli.AuditAsync(args, services.GetRequiredService<AuditLog>(), Console.Out);
                    }

                case "check" when args.Length > 1:
                    var options = Configuration([]).GetSection(TablegateOptions.Section).Get<TablegateOptions>() ?? new TablegateOptions();
                    var result = new QueryGuard(options.ToAllowlist(), options.MaxQueryLength).Check(args[1]);
                    Console.WriteLine(result.Allowed ? "allowed" : $"blocked by the app check ({result.Rule}): {result.Message}");
                    return result.Allowed ? 0 : 1;
                default:
                    await Console.Error.WriteLineAsync(Usage);
                    return 2;
            }
        }
        catch (InvalidOperationException e)
        {
            await Console.Error.WriteLineAsync($"tablegate: {e.Message}");
            return 1;
        }
    }

    public static async Task RunStdioAsync(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { Args = args, ContentRootPath = AppContext.BaseDirectory });
        AddConfigFile(builder.Configuration);

        // Standard output carries the protocol, so every log line goes to standard error.
        builder.Logging.ClearProviders();
        builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);

        builder.Services.AddTablegate(builder.Configuration, "stdio");
        builder.Services.AddMcpServer(ConfigureServer).WithStdioServerTransport().AddTablegateTools();
        using var host = builder.Build();
        await Setup.EnsureReaderIsReadOnlyAsync(host.Services);
        await host.RunAsync();
    }

    /// <summary>The HTTP server, built but not started, so tests can start it on a port of their own.</summary>
    public static WebApplication BuildHttp(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ContentRootPath = AppContext.BaseDirectory });
        AddConfigFile(builder.Configuration);
        configure?.Invoke(builder);

        var token = builder.Configuration[$"{TablegateOptions.Section}:HttpToken"];
        HttpTokenAuth.Validate(token);

        builder.Services.AddTablegate(builder.Configuration, "http");
        builder.Services.AddMcpServer(ConfigureServer).WithHttpTransport().AddTablegateTools();

        var app = builder.Build();
        app.UseBearerToken(token!, "/health");
        app.MapGet("/health", () => Results.Text("ok"));
        app.MapMcp("/mcp");
        return app;
    }

    private static void ConfigureServer(McpServerOptions options)
    {
        options.ServerInfo = new Implementation { Name = "tablegate", Version = Version };
        options.ServerInstructions = Instructions;
    }

    private static ServiceProvider CliServices(string[] args)
    {
        var configuration = Configuration(args);
        var services = new ServiceCollection();
        Databases.DisableSqlRewriting();
        services.AddSingleton(Databases.Audit(configuration.GetConnectionString("Audit")
            ?? throw new InvalidOperationException("ConnectionStrings:Audit is missing.")));
        services.AddSingleton<ProposalStore>();
        services.AddSingleton<AuditLog>();
        return services.BuildServiceProvider();
    }

    private static IConfiguration Configuration(string[] args)
    {
        var builder = new ConfigurationManager();
        builder.SetBasePath(AppContext.BaseDirectory).AddJsonFile("appsettings.json", optional: true);
        AddConfigFile(builder);
        builder.AddEnvironmentVariables();
        return builder;
    }

    /// <summary>TABLEGATE_CONFIG names a JSON file of your own: your tables, columns and limits.</summary>
    private static void AddConfigFile(IConfigurationBuilder configuration)
    {
        var path = Environment.GetEnvironmentVariable("TABLEGATE_CONFIG");
        if (!string.IsNullOrWhiteSpace(path))
        {
            configuration.AddJsonFile(Path.GetFullPath(path), optional: false);
        }
    }
}
