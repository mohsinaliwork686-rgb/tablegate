using System.Diagnostics;

using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

using Tablegate.Eval;

namespace Tablegate.Server.Tests;

/// <summary>tablegate.dll started as a child process, the way Claude Desktop and Claude Code start it.</summary>
public class StdioServerTests(DatabaseFixture db)
{
    private static readonly string ServerDll = Path.Combine(AppContext.BaseDirectory, "tablegate.dll");

    [Fact]
    public async Task Serves_the_tools_over_standard_input_and_output()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var stderr = new List<string>();
        await using var client = await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
        {
            Command = DotnetHost.Path,
            Arguments = [ServerDll, "stdio"],
            EnvironmentVariables = new Dictionary<string, string?>
            {
                ["ConnectionStrings__Reader"] = db.Database.ReaderConnectionString,
                ["ConnectionStrings__Audit"] = db.Database.AppConnectionString,
            },
            StandardErrorLines = line => { lock (stderr) { stderr.Add(line); } },
        }), cancellationToken: cancellation);

        Assert.Equal(4, (await client.ListToolsAsync(cancellationToken: cancellation)).Count);
        var result = await client.CallToolAsync("run_query", new Dictionary<string, object?> { ["sql"] = "SELECT count(*) AS parts FROM parts" }, cancellationToken: cancellation);
        Assert.Contains("[[80]]", ((TextContentBlock)result.Content[0]).Text, StringComparison.Ordinal);
        Assert.Equal("stdio", await db.ScalarAsync<string>("SELECT transport FROM tablegate.audit_log WHERE tool = 'run_query' AND arguments->>'sql' = 'SELECT count(*) AS parts FROM parts' ORDER BY audit_id DESC LIMIT 1"));
    }

    [Fact]
    public async Task Refuses_to_start_as_a_role_that_can_write()
    {
        var start = new ProcessStartInfo(DotnetHost.Path, [ServerDll, "stdio"])
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            RedirectStandardInput = true,
        };
        start.Environment["ConnectionStrings__Reader"] = db.Database.AdminConnectionString;
        start.Environment["ConnectionStrings__Audit"] = db.Database.AppConnectionString;
        using var process = Process.Start(start)!;
        var stderr = await process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        var stdout = await process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, process.ExitCode);
        Assert.Contains("it is a superuser", stderr, StringComparison.Ordinal);
        Assert.Empty(stdout);
    }
}
