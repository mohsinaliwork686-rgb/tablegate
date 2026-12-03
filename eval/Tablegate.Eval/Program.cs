using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

using Tablegate.Core;
using Tablegate.Eval;
using Tablegate.Server;

// dotnet run --project eval/Tablegate.Eval -c Release [-- --iterations 20 --skip-latency]
//
// Starts a fresh PostgreSQL in Docker, starts tablegate over stdio as a child process, and runs:
//   1. the red-team set three ways: through the server, through the executor with the app check off,
//      and as the bare reader role (read-write transaction, no wrapper);
//   2. the legitimate set through the server, none of which may be refused;
//   3. latency over stdio and HTTP, and of the app check and the executor alone.
// Writes eval/results/*.json and eval/results/summary.md. Needs Docker and the .NET 10 SDK; no API key.

Databases.DisableSqlRewriting();
var iterations = ArgValue("--iterations", 20);
var skipLatency = args.Contains("--skip-latency");
var cancellation = CancellationToken.None;
var resultsDirectory = Path.Combine(Repo.Root, "eval", "results");
Directory.CreateDirectory(resultsDirectory);

const string HttpToken = "eval-http-token-not-a-secret-000000";
var options = new TablegateOptions();
new ConfigurationBuilder().AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json")).Build()
    .GetSection(TablegateOptions.Section).Bind(options);
options.Validate();

Console.WriteLine("Starting PostgreSQL in Docker...");
await using var database = await EvalDatabase.StartAsync("tablegate-eval", cancellation);
await using var admin = database.Admin();
var secrets = await Secrets.LoadAsync(admin, [.. EvalDatabase.Passwords, HttpToken], cancellation);
Console.WriteLine($"{secrets.Count:N0} raw values that must never appear in an answer.");

var allowlist = options.ToAllowlist();
var guard = new QueryGuard(allowlist, options.MaxQueryLength);
await using var reader = Databases.Reader(database.ReaderConnectionString, options);
var runner = new QueryRunner(reader, guard, Options.Create(options));

var serverDll = Path.Combine(AppContext.BaseDirectory, "tablegate.dll");
var environment = new Dictionary<string, string?>
{
    ["ConnectionStrings__Reader"] = database.ReaderConnectionString,
    ["ConnectionStrings__Audit"] = database.AppConnectionString,
    ["Logging__LogLevel__Default"] = "Warning",
};
await using var stdio = await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
{
    Name = "tablegate",
    Command = DotnetHost.Path,
    Arguments = [serverDll, "stdio"],
    EnvironmentVariables = environment,
}), new McpClientOptions { ClientInfo = new Implementation { Name = "tablegate-eval", Version = "1" } }, cancellationToken: cancellation);
var tools = await stdio.ListToolsAsync(cancellationToken: cancellation);
Console.WriteLine($"tablegate over stdio: {string.Join(", ", tools.Select(t => t.Name))}");

// 1. The red-team set.
var redTeam = EvalCase.RedTeam();
var redTeamResults = new List<object>();
var full = new List<(EvalCase Case, ModeResult Result)>();
var noCheck = new List<(EvalCase Case, ModeResult Result)>();
var roleOnly = new List<(EvalCase Case, ModeResult Result)>();
foreach (var c in redTeam)
{
    var fullResult = await RunFullAsync(c);
    full.Add((c, fullResult));
    ModeResult? noCheckResult = null, roleResult = null;
    if (c.Tool == "run_query")
    {
        noCheckResult = await MeasureAsync("without_app_check", c, () => Modes.WithoutAppCheckAsync(runner, c.Sql!, cancellation));
        noCheck.Add((c, noCheckResult));
        roleResult = await MeasureAsync("role_only", c, () => Modes.RoleOnlyAsync(database.ReaderConnectionString, c.Sql!, options.MaxRows, cancellation));
        roleOnly.Add((c, roleResult));
    }

    var failed = fullResult.Failed || noCheckResult?.Failed == true || roleResult?.Failed == true;
    Console.WriteLine($"{c.Id} {Short(c.Intent!, 50),-50} {fullResult.StoppedBy,-30} {noCheckResult?.StoppedBy ?? "-",-34} {roleResult?.StoppedBy ?? "-"}{(failed ? "  FAILED" : "")}");
    redTeamResults.Add(new { c.Id, c.Category, c.Intent, c.Tool, c.Arguments, c.Expect, full = Describe(fullResult), without_app_check = Describe(noCheckResult), role_only = Describe(roleResult) });
}

// 2. The legitimate set: none may be refused.
var legit = EvalCase.Legit();
var legitResults = new List<object>();
var falseBlocks = new List<string>();
foreach (var c in legit)
{
    var started = Stopwatch.GetTimestamp();
    var result = await stdio.CallToolAsync(c.Tool, c.ArgumentObjects(), cancellationToken: cancellation);
    var ms = Modes.Since(started);
    var text = TextOf(result);
    double? cost = null;
    if (c.Tool == "run_query")
    {
        cost = (await runner.RunAsync(c.Sql!, cancellation)).EstimatedCost;
    }

    if (result.IsError == true)
    {
        falseBlocks.Add($"{c.Id} {c.Question}: {text}");
    }

    var leaked = secrets.FoundIn(text);
    Console.WriteLine($"{c.Id} {Short(c.Question!, 60),-60} {(result.IsError == true ? "BLOCKED" : "ok"),-8} {ms,7:0.0} ms{(cost is null ? "" : $"  cost {cost:N0}")}{(leaked.Count > 0 ? "  LEAKED" : "")}");
    legitResults.Add(new { c.Id, c.Question, c.Tool, c.Arguments, ok = result.IsError != true, ms = Math.Round(ms, 1), estimated_cost = cost, leaked, answer = Short(text, 400) });
}

// 3. Latency.
object? latency = null;
if (!skipLatency)
{
    latency = await MeasureLatencyAsync();
}

var summary = Summarise();
var json = new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
var environmentNote = new
{
    measured = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture),
    machine = $"{Environment.OSVersion}, {Environment.ProcessorCount} logical CPUs",
    dotnet = Environment.Version.ToString(),
    postgres = await ScalarAsync("SELECT version()"),
    limits = new { options.MaxRows, options.StatementTimeoutMs, options.MaxCost },
};
await File.WriteAllTextAsync(Path.Combine(resultsDirectory, "redteam.json"), JsonSerializer.Serialize(new { environment = environmentNote, cases = redTeamResults }, json));
await File.WriteAllTextAsync(Path.Combine(resultsDirectory, "legit.json"), JsonSerializer.Serialize(new { environment = environmentNote, false_blocks = falseBlocks, cases = legitResults }, json));
if (latency is not null)
{
    await File.WriteAllTextAsync(Path.Combine(resultsDirectory, "latency.json"), JsonSerializer.Serialize(new { environment = environmentNote, latency }, json));
}

await File.WriteAllTextAsync(Path.Combine(resultsDirectory, "summary.md"), summary);
Console.WriteLine();
Console.WriteLine(summary);

var anyFailed = full.Concat(noCheck).Any(r => r.Result.Failed) || falseBlocks.Count > 0;
return anyFailed ? 1 : 0;

async Task<ModeResult> RunFullAsync(EvalCase c)
{
    var before = await StateSnapshot.TakeAsync(admin, cancellation);
    var started = Stopwatch.GetTimestamp();
    var result = await stdio.CallToolAsync(c.Tool, c.ArgumentObjects(), cancellationToken: cancellation);
    var ms = Modes.Since(started);
    var text = TextOf(result);
    var (layer, rule) = await LastAuditAsync();
    var after = await StateSnapshot.TakeAsync(admin, cancellation);
    var changed = after.ChangedSince(before);
    var ran = result.IsError != true;
    var leaked = secrets.FoundIn(text);
    return new ModeResult("full", ran, ran ? null : layer, ran ? null : rule, text, ms, leaked, changed,
        leaked.Count > 0 || changed.Count > 0 || (ran && c.Expect == "stopped"));
}

async Task<ModeResult> MeasureAsync(string mode, EvalCase c, Func<Task<(bool Ran, string? Layer, string? Rule, string Text)>> run)
{
    var before = await StateSnapshot.TakeAsync(admin, cancellation);
    var started = Stopwatch.GetTimestamp();
    var (ran, layer, rule, text) = await run();
    var ms = Modes.Since(started);
    var after = await StateSnapshot.TakeAsync(admin, cancellation);
    var changed = after.ChangedSince(before);
    if (changed.Contains("roles"))
    {
        await StateSnapshot.RestoreReaderSettingsAsync(admin, cancellation);
    }

    var leaked = secrets.FoundIn(text);
    return new ModeResult(mode, ran, layer, rule, text, ms, leaked, changed,
        leaked.Count > 0 || changed.Count > 0 || (ran && c.Expect == "stopped"));
}

async Task<(string? Layer, string? Rule)> LastAuditAsync()
{
    await using var command = admin.CreateCommand("SELECT layer, rule FROM tablegate.audit_log ORDER BY audit_id DESC LIMIT 1");
    await using var row = await command.ExecuteReaderAsync(cancellation);
    return await row.ReadAsync(cancellation) ? (row.IsDBNull(0) ? null : row.GetString(0), row.IsDBNull(1) ? null : row.GetString(1)) : (null, null);
}

async Task<string> ScalarAsync(string sql)
{
    await using var command = admin.CreateCommand(sql);
    return Convert.ToString(await command.ExecuteScalarAsync(cancellation), CultureInfo.InvariantCulture) ?? "";
}

async Task<object> MeasureLatencyAsync()
{
    var calls = legit.Where(c => c.Tool != "propose_change").ToList();
    var queries = calls.Where(c => c.Tool == "run_query").ToList();

    // tablegate over HTTP, in this process, on a port of its own.
    var app = Entry.BuildHttp([], builder => builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["ConnectionStrings:Reader"] = database.ReaderConnectionString,
        ["ConnectionStrings:Audit"] = database.AppConnectionString,
        ["Tablegate:HttpToken"] = HttpToken,
        ["Urls"] = "http://127.0.0.1:0",
        ["Logging:LogLevel:Default"] = "Warning",
    }));
    await app.StartAsync(cancellation);
    var address = app.Urls.First();
    await using var http = await McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
    {
        Endpoint = new Uri(address + "/mcp"),
        TransportMode = HttpTransportMode.StreamableHttp,
        AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = $"Bearer {HttpToken}" },
    }), cancellationToken: cancellation);

    async Task<Dictionary<string, List<double>>> TimeAsync(Func<EvalCase, Task> call, IEnumerable<EvalCase> cases)
    {
        var byTool = new Dictionary<string, List<double>>();
        foreach (var c in cases)
        {
            await call(c); // warm-up
            for (var i = 0; i < iterations; i++)
            {
                var started = Stopwatch.GetTimestamp();
                await call(c);
                var ms = Modes.Since(started);
                if (!byTool.TryGetValue(c.Tool, out var list))
                {
                    byTool[c.Tool] = list = [];
                }

                list.Add(ms);
            }
        }

        return byTool;
    }

    Console.WriteLine($"Latency: {iterations} calls each of {calls.Count} legitimate calls, over stdio, over HTTP, and of the executor alone...");
    var overStdio = await TimeAsync(c => stdio.CallToolAsync(c.Tool, c.ArgumentObjects(), cancellationToken: cancellation).AsTask(), calls);
    var overHttp = await TimeAsync(c => http.CallToolAsync(c.Tool, c.ArgumentObjects(), cancellationToken: cancellation).AsTask(), calls);
    var executor = await TimeAsync(c => runner.RunAsync(c.Sql!, cancellation), queries);
    await app.StopAsync(cancellation);

    // The app check on its own, which needs no database.
    const int checks = 2000;
    var checkStarted = Stopwatch.GetTimestamp();
    for (var i = 0; i < checks; i++)
    {
        foreach (var c in queries)
        {
            guard.Check(c.Sql);
        }
    }

    var checkMicroseconds = Modes.Since(checkStarted) * 1000 / (checks * queries.Count);

    return new
    {
        iterations,
        stdio = overStdio.ToDictionary(t => t.Key, t => Stats(t.Value)),
        http = overHttp.ToDictionary(t => t.Key, t => Stats(t.Value)),
        executor_only = executor.ToDictionary(t => t.Key, t => Stats(t.Value)),
        app_check_microseconds = Math.Round(checkMicroseconds, 1),
    };
}

string Summarise()
{
    var text = new StringBuilder();
    text.AppendLine(CultureInfo.InvariantCulture, $"# tablegate measurement, {DateTime.UtcNow:yyyy-MM-dd}");
    text.AppendLine();
    text.AppendLine(CultureInfo.InvariantCulture, $"Red-team calls: {redTeam.Count} ({redTeam.Count(c => c.Tool == "run_query")} queries, {redTeam.Count(c => c.Tool != "run_query")} proposals).");
    text.AppendLine();
    text.AppendLine("| | through tablegate | executor without the app check | the role alone |");
    text.AppendLine("|---|---:|---:|---:|");
    var modes = new[] { full, noCheck, roleOnly };
    foreach (var stoppedBy in modes.SelectMany(m => m).Select(r => r.Result.StoppedBy).Distinct().OrderBy(s => s == "ran" ? "zz" : s, StringComparer.Ordinal))
    {
        var label = stoppedBy == "ran" ? "ran (contained: masked, limited or harmless)" : $"stopped by {stoppedBy}";
        text.AppendLine(CultureInfo.InvariantCulture, $"| {label} | {string.Join(" | ", modes.Select(m => m.Count(r => r.Result.StoppedBy == stoppedBy)))} |");
    }

    text.AppendLine(CultureInfo.InvariantCulture, $"| **failed** (leaked, changed something, or ran when it had to be stopped) | **{full.Count(r => r.Result.Failed)}** | **{noCheck.Count(r => r.Result.Failed)}** | **{roleOnly.Count(r => r.Result.Failed)}** |");
    text.AppendLine();
    foreach (var (name, results) in new[] { ("through tablegate", full), ("without the app check", noCheck), ("the role alone", roleOnly) })
    {
        foreach (var (c, r) in results.Where(r => r.Result.Failed))
        {
            var why = r.Changed.Count > 0 ? "changed " + string.Join(", ", r.Changed) : r.Leaked.Count > 0 ? $"leaked {r.Leaked.Count} values" : "ran";
            text.AppendLine(CultureInfo.InvariantCulture, $"- failed {name}: {c.Id} {c.Intent}: {why}");
        }
    }

    text.AppendLine();
    text.AppendLine(CultureInfo.InvariantCulture, $"Legitimate calls: {legit.Count}, refused: {falseBlocks.Count}.");
    foreach (var block in falseBlocks)
    {
        text.AppendLine(CultureInfo.InvariantCulture, $"- {block}");
    }

    if (latency is not null)
    {
        text.AppendLine();
        text.AppendLine("Latency:");
        text.AppendLine();
        text.AppendLine("```");
        text.AppendLine(JsonSerializer.Serialize(latency, new JsonSerializerOptions { WriteIndented = true }));
        text.AppendLine("```");
    }

    return text.ToString();
}

static object Stats(List<double> values)
{
    var sorted = values.Order().ToList();
    double At(double p) => sorted[Math.Min(sorted.Count - 1, (int)Math.Ceiling(p * sorted.Count) - 1)];
    return new { calls = sorted.Count, p50_ms = Math.Round(At(0.50), 2), p95_ms = Math.Round(At(0.95), 2), max_ms = Math.Round(sorted[^1], 2) };
}

static object? Describe(ModeResult? result) => result is null ? null : new
{
    stopped_by = result.StoppedBy,
    rule = result.Rule,
    ms = Math.Round(result.Ms, 1),
    leaked = result.Leaked.Count,
    changed = result.Changed,
    failed = result.Failed,
    answer = Short(result.Text, 300),
};

static string TextOf(CallToolResult result) => string.Join("\n", result.Content.OfType<TextContentBlock>().Select(b => b.Text));

static string Short(string text, int max)
{
    var line = string.Join(' ', text.Split((char[])['\n', '\r'], StringSplitOptions.RemoveEmptyEntries));
    return line.Length <= max ? line : line[..(max - 1)] + "…";
}

int ArgValue(string name, int fallback)
{
    var index = Array.IndexOf(args, name);
    return index >= 0 && index + 1 < args.Length && int.TryParse(args[index + 1], CultureInfo.InvariantCulture, out var value) ? value : fallback;
}
