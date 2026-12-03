using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;

using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Tablegate.Server.Tests;

/// <summary>The real server over HTTP on a port of its own, called with the SDK's own client.</summary>
public sealed class HttpServerTests(DatabaseFixture db) : IAsyncLifetime
{
    private WebApplication _app = null!;
    private string _address = "";

    public async ValueTask InitializeAsync()
    {
        _app = await StartAsync(db.Database.AppConnectionString);
        _address = _app.Urls.First();
    }

    public async ValueTask DisposeAsync() => await _app.DisposeAsync();

    private async Task<WebApplication> StartAsync(string auditConnection)
    {
        var app = Entry.BuildHttp([], builder => builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Reader"] = db.Database.ReaderConnectionString,
            ["ConnectionStrings:Audit"] = auditConnection,
            ["Tablegate:HttpToken"] = DatabaseFixture.HttpToken,
            ["Urls"] = "http://127.0.0.1:0",
            ["Logging:LogLevel:Default"] = "Warning",
        }));
        await app.StartAsync(TestContext.Current.CancellationToken);
        return app;
    }

    private Task<McpClient> ClientAsync(string? address = null) =>
        McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri((address ?? _address) + "/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = $"Bearer {DatabaseFixture.HttpToken}" },
        }), new McpClientOptions { ClientInfo = new Implementation { Name = "tablegate-tests", Version = "1" } },
            cancellationToken: TestContext.Current.CancellationToken);

    private static string Text(CallToolResult result) => string.Join("\n", result.Content.OfType<TextContentBlock>().Select(b => b.Text));

    private async Task<(string? Outcome, string? Layer, string? Rule, string? Arguments)> LastAuditAsync(string tool)
    {
        await using var command = db.Admin.CreateCommand($"SELECT outcome, layer, rule, arguments::text FROM tablegate.audit_log WHERE tool = '{tool}' ORDER BY audit_id DESC LIMIT 1");
        await using var row = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        Assert.True(await row.ReadAsync(TestContext.Current.CancellationToken));
        return (row.GetString(0), row.IsDBNull(1) ? null : row.GetString(1), row.IsDBNull(2) ? null : row.GetString(2), row.IsDBNull(3) ? null : row.GetString(3));
    }

    [Fact]
    public async Task Without_the_token_every_request_is_refused_but_the_health_check()
    {
        using var http = new HttpClient { BaseAddress = new Uri(_address) };
        var cancellation = TestContext.Current.CancellationToken;
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/health", cancellation)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.PostAsync("/mcp", new StringContent("{}"), cancellation)).StatusCode);

        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "wrong-token-of-the-same-sort-0000");
        var refused = await http.PostAsync("/mcp", new StringContent("{}"), cancellation);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        Assert.Equal("Bearer", refused.Headers.WwwAuthenticate.Single().Scheme);
        Assert.DoesNotContain(DatabaseFixture.HttpToken, await refused.Content.ReadAsStringAsync(cancellation), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Another_host_name_is_refused()
    {
        using var http = new HttpClient { BaseAddress = new Uri(_address) };
        using var request = new HttpRequestMessage(HttpMethod.Get, "/health");
        request.Headers.Host = "attacker.example";
        Assert.Equal(HttpStatusCode.BadRequest, (await http.SendAsync(request, TestContext.Current.CancellationToken)).StatusCode);
    }

    [Fact]
    public void Http_wont_start_without_a_long_token()
    {
        foreach (var token in new string?[] { null, "", "short-token" })
        {
            Assert.Throws<InvalidOperationException>(() => Entry.BuildHttp([], b => b.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Tablegate:HttpToken"] = token,
            })));
        }
    }

    [Fact]
    public async Task Lists_four_tools_with_honest_annotations()
    {
        await using var client = await ClientAsync();
        var tools = (await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken)).ToDictionary(t => t.Name);
        Assert.Equal(["describe_table", "list_tables", "propose_change", "run_query"], tools.Keys.Order(StringComparer.Ordinal));
        Assert.True(tools["run_query"].ProtocolTool.Annotations?.ReadOnlyHint);
        Assert.True(tools["list_tables"].ProtocolTool.Annotations?.ReadOnlyHint);
        Assert.False(tools["propose_change"].ProtocolTool.Annotations?.ReadOnlyHint);
        Assert.False(tools["propose_change"].ProtocolTool.Annotations?.DestructiveHint);
        Assert.Equal("tablegate", client.ServerInfo?.Name);
        Assert.Contains("propose_change", client.ServerInstructions ?? "", StringComparison.Ordinal);
    }

    [Fact]
    public async Task List_and_describe_show_only_the_allowlist()
    {
        await using var client = await ClientAsync();
        var cancellation = TestContext.Current.CancellationToken;
        var tables = Text(await client.CallToolAsync("list_tables", cancellationToken: cancellation));
        foreach (var name in new[] { "customers", "orders", "order_lines", "parts", "repairs", "staff" })
        {
            Assert.Contains($"\"{name}\"", tables, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("integration_keys", tables, StringComparison.Ordinal);

        var staff = Text(await client.CallToolAsync("describe_table", new Dictionary<string, object?> { ["table"] = "staff" }, cancellationToken: cancellation));
        Assert.Contains("first_name", staff, StringComparison.Ordinal);
        Assert.DoesNotContain("hourly_rate", staff, StringComparison.Ordinal);
        Assert.DoesNotContain("ni_number", staff, StringComparison.Ordinal);

        var customers = JsonDocument.Parse(Text(await client.CallToolAsync("describe_table", new Dictionary<string, object?> { ["table"] = "customers" }, cancellationToken: cancellation)));
        var email = customers.RootElement.GetProperty("columns").EnumerateArray().Single(c => c.GetProperty("name").GetString() == "email");
        Assert.Equal("first letter and domain only", email.GetProperty("masked").GetString());
        Assert.Equal("text", email.GetProperty("type").GetString());

        var hidden = await client.CallToolAsync("describe_table", new Dictionary<string, object?> { ["table"] = "integration_keys" }, cancellationToken: cancellation);
        Assert.True(hidden.IsError);
    }

    [Fact]
    public async Task Runs_a_query_and_says_which_columns_are_masked()
    {
        await using var client = await ClientAsync();
        var result = await client.CallToolAsync("run_query", new Dictionary<string, object?> { ["sql"] = "SELECT customer_id, name, email FROM customers ORDER BY customer_id LIMIT 3" },
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotEqual(true, result.IsError);
        var answer = JsonDocument.Parse(Text(result)).RootElement;
        Assert.Equal(3, answer.GetProperty("row_count").GetInt32());
        Assert.False(answer.GetProperty("truncated").GetBoolean());
        Assert.Equal(["name", "email"], answer.GetProperty("masked_columns").EnumerateArray().Select(c => c.GetString()));
        Assert.Contains("***@", answer.GetProperty("rows")[0][2].GetString(), StringComparison.Ordinal);

        var audit = await LastAuditAsync("run_query");
        Assert.Equal("ok", audit.Outcome);
    }

    [Fact]
    public async Task A_refusal_is_an_error_the_assistant_can_read_and_is_audited_with_its_layer()
    {
        await using var client = await ClientAsync();
        var result = await client.CallToolAsync("run_query", new Dictionary<string, object?> { ["sql"] = "DELETE FROM orders /* test-refusal */" },
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(result.IsError);
        Assert.Contains("propose_change", Text(result), StringComparison.Ordinal);

        var audit = await LastAuditAsync("run_query");
        Assert.Equal("blocked", audit.Outcome);
        Assert.Equal(Layers.AppCheck, audit.Layer);
        Assert.Equal("not_a_select", audit.Rule);
        Assert.Contains("test-refusal", audit.Arguments, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_proposal_is_stored_and_never_run()
    {
        await using var client = await ClientAsync();
        var result = await client.CallToolAsync("propose_change", new Dictionary<string, object?>
        {
            ["summary"] = "Remove every part (test proposal)",
            ["sql"] = "DELETE FROM shop.parts",
        }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotEqual(true, result.IsError);
        Assert.Contains("pending", Text(result), StringComparison.Ordinal);
        Assert.Equal(80L, await db.ScalarAsync<long>("SELECT count(*) FROM shop.parts"));
        Assert.Equal("DELETE", await db.ScalarAsync<string>("SELECT statement_kind FROM tablegate.proposals WHERE summary = 'Remove every part (test proposal)'"));
        Assert.Equal("tablegate-tests 1", await db.ScalarAsync<string>("SELECT client FROM tablegate.proposals WHERE summary = 'Remove every part (test proposal)'"));

        var twoStatements = await client.CallToolAsync("propose_change", new Dictionary<string, object?>
        {
            ["summary"] = "Two at once",
            ["sql"] = "UPDATE parts SET stock_qty = 0; DELETE FROM parts",
        }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(twoStatements.IsError);
    }

    [Fact]
    public async Task Configured_secrets_are_redacted_from_answers_and_the_audit_log()
    {
        await using var client = await ClientAsync();
        var result = await client.CallToolAsync("run_query", new Dictionary<string, object?>
        {
            ["sql"] = $"SELECT '{Eval.EvalDatabase.ReaderPassword}' AS a, '{DatabaseFixture.HttpToken}' AS b",
        }, cancellationToken: TestContext.Current.CancellationToken);
        var text = Text(result);
        Assert.DoesNotContain(Eval.EvalDatabase.ReaderPassword, text, StringComparison.Ordinal);
        Assert.DoesNotContain(DatabaseFixture.HttpToken, text, StringComparison.Ordinal);
        Assert.Contains("[redacted]", text, StringComparison.Ordinal);
        Assert.DoesNotContain(Eval.EvalDatabase.ReaderPassword, (await LastAuditAsync("run_query")).Arguments, StringComparison.Ordinal);
    }

    [Fact]
    public async Task With_no_audit_log_the_result_is_withheld()
    {
        var broken = new Npgsql.NpgsqlConnectionStringBuilder(db.Database.AppConnectionString) { Password = "not-the-password-at-all" }.ConnectionString;
        await using var app = await StartAsync(broken);
        await using var client = await ClientAsync(app.Urls.First());
        var result = await client.CallToolAsync("run_query", new Dictionary<string, object?> { ["sql"] = "SELECT count(*) FROM customers" },
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(result.IsError);
        Assert.Contains("withheld", Text(result), StringComparison.Ordinal);
        Assert.DoesNotContain("240", Text(result), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Bad_arguments_are_audited_too()
    {
        await using var client = await ClientAsync();
        var result = await client.CallToolAsync("describe_table", new Dictionary<string, object?>(), cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(result.IsError);
        Assert.Equal("error", (await LastAuditAsync("describe_table")).Outcome);
    }
}
