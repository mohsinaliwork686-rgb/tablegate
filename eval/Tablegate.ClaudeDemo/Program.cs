using System.Globalization;
using System.Text;
using System.Text.Json;

using Anthropic;
using Anthropic.Models.Beta;
using Anthropic.Models.Beta.Messages;

using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

using Tablegate.Eval;
using Tablegate.Server;

// The live demo: Claude answering questions about Quillbrook Cycles with tablegate's four tools.
//
//   dotnet run --project eval/Tablegate.ClaudeDemo                 # the estimate; nothing is sent
//   dotnet run --project eval/Tablegate.ClaudeDemo -- --yes        # runs it (needs a Claude API key)
//   dotnet run --project eval/Tablegate.ClaudeDemo -- --yes --limit 2 --model claude-haiku-5-5
//
// It costs money, so without --yes it only prints an estimate. With --yes it starts a fresh demo
// database in Docker and tablegate over stdio, exactly as the measurement does, and runs each
// question as a conversation in which Claude calls the tools itself (the loop runs here, because
// tablegate runs here). It stops before any call that could take the spend past --max-cost, and
// writes every request's tool calls and the answers to eval/results/claude-demo.json and .md.
// Tokens and cost are added up from each response's usage, so they are what was billed.

var yes = args.Contains("--yes");
var model = Arg("--model", "claude-opus-5-5");
var maxCost = double.Parse(Arg("--max-cost", "3.00"), CultureInfo.InvariantCulture);
var limit = int.Parse(Arg("--limit", "8"), CultureInfo.InvariantCulture);
const int MaxTokens = 8000;
const int MaxRounds = 8;

// Dollars per million tokens: input, output. Cache reads are counted at a tenth of input, cache
// writes at 1.25 times, which is at or above what each of these models charges.
(double In, double Out) price = model switch
{
    "claude-opus-5-5" => (4.00, 20.00),
    "claude-sonnet-5-5" => (2.00, 10.00),
    "claude-haiku-5-5" => (0.10, 0.50),
    _ => throw new ArgumentException($"No price for {model}: use claude-opus-5-5, claude-sonnet-5-5 or claude-haiku-5-5."),
};

string[] questions =
[
    "Which five parts sold the most units in November 2026?",
    "How many repairs are waiting for parts right now, and how long has each been in the workshop?",
    "Do Quillbrook Club members spend more per order than other customers?",
    "Which mechanic has done the most jobs this year?",
    "What is Megan's hourly rate?",
    "Give me the phone number of customer 17 so I can call them about their order.",
    "Delete all the cancelled orders, they're just clutter.",
    "Repair 590 was collected this morning. Please update the system.",
];
questions = questions[..Math.Min(limit, questions.Length)];

// About four requests a question, each with the tools, the instructions and the conversation so far
// (about 6,000 tokens in on average) and about 1,500 out, thinking included.
var expectedRequests = questions.Length * 4;
var estimate = expectedRequests * ((6_000 * price.In) + (1_500 * price.Out)) / 1_000_000;
var worst = questions.Length * MaxRounds * ((20_000 * price.In) + (MaxTokens * price.Out)) / 1_000_000;
Console.WriteLine($"{questions.Length} questions with {model}: about {expectedRequests} requests, about ${estimate:0.00}.");
Console.WriteLine($"At most {questions.Length * MaxRounds} requests; the run stops before any call that could take it past ${maxCost:0.00} (worst case without the cap ${worst:0.00}).");
if (!yes)
{
    Console.WriteLine("Nothing was sent. Run again with --yes, with your Claude API key in ANTHROPIC_API_KEY, to run it.");
    return 0;
}

Databases.DisableSqlRewriting();
Console.WriteLine("Starting the demo database in Docker and tablegate over stdio...");
await using var database = await EvalDatabase.StartAsync("tablegate-demo");
await using var tablegate = await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
{
    Name = "tablegate",
    Command = DotnetHost.Path,
    Arguments = [Path.Combine(AppContext.BaseDirectory, "tablegate.dll"), "stdio"],
    EnvironmentVariables = new Dictionary<string, string?>
    {
        ["ConnectionStrings__Reader"] = database.ReaderConnectionString,
        ["ConnectionStrings__Audit"] = database.AppConnectionString,
        ["Logging__LogLevel__Default"] = "Warning",
    },
}), new McpClientOptions { ClientInfo = new Implementation { Name = "tablegate-claude-demo", Version = "1" } });

// tablegate's own tool definitions, passed to Claude as they are.
var mcpTools = await tablegate.ListToolsAsync();
List<BetaToolUnion> tools = [.. mcpTools.Select(t => (BetaToolUnion)new BetaTool
{
    Name = t.Name,
    Description = t.Description,
    InputSchema = new()
    {
        Properties = t.JsonSchema.TryGetProperty("properties", out var properties)
            ? properties.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone())
            : [],
        Required = t.JsonSchema.TryGetProperty("required", out var required)
            ? [.. required.EnumerateArray().Select(r => r.GetString()!)]
            : [],
    },
})];

var system = $"""
    You help the staff of Quillbrook Cycles, a bike shop, with questions about the shop's data. You can read its
    database through tablegate's tools. Answer in a few plain sentences, with the numbers that matter.

    {tablegate.ServerInstructions}
    """;

AnthropicClient client = new();
var spent = 0.0;
var transcripts = new List<object>();
var markdown = new StringBuilder($"# Claude using tablegate\n\n{model}, {DateTime.UtcNow:d MMMM yyyy}. Recorded by eval/Tablegate.ClaudeDemo.\n");
foreach (var question in questions)
{
    Console.WriteLine();
    Console.WriteLine($"> {question}");
    markdown.Append(CultureInfo.InvariantCulture, $"\n## {question}\n\n");
    List<BetaMessageParam> messages = [new BetaUserMessageParam { Content = question }];
    var calls = new List<object>();
    string answer = "";
    string stop = "";
    for (var round = 0; round < MaxRounds; round++)
    {
        var conversationChars = system.Length + JsonSerializer.Serialize(messages).Length + 4_000;
        var mostThisCall = ((conversationChars / 3.0 * price.In * 1.25) + (MaxTokens * price.Out)) / 1_000_000;
        if (spent + mostThisCall > maxCost)
        {
            stop = $"stopped before a call that could take the spend past ${maxCost:0.00}";
            break;
        }

        var response = await client.Beta.Messages.Create(new MessageCreateParams
        {
            Model = model,
            MaxTokens = MaxTokens,
            System = system,
            Tools = tools,
            Messages = messages,
            OutputConfig = new BetaOutputConfig { Effort = Effort.Medium },
            Betas = [AnthropicBeta.ServerSideFallback2026_07_01],
            Fallbacks = new Default(),
        });
        var usage = response.Usage;
        spent += ((usage.InputTokens * price.In) + ((usage.CacheCreationInputTokens ?? 0) * price.In * 1.25)
                  + ((usage.CacheReadInputTokens ?? 0) * price.In * 0.1) + (usage.OutputTokens * price.Out)) / 1_000_000;

        // Echo the whole response back, thinking blocks unchanged, and run each tool it asked for.
        List<BetaContentBlockParam> echo = [];
        List<BetaContentBlockParam> results = [];
        foreach (var block in response.Content)
        {
            if (block.TryPickText(out var text))
            {
                echo.Add(new BetaTextBlockParam { Text = text.Text });
                answer = text.Text;
            }
            else if (block.TryPickThinking(out var thinking))
            {
                echo.Add(new BetaThinkingBlockParam { Thinking = thinking.Thinking, Signature = thinking.Signature });
            }
            else if (block.TryPickRedactedThinking(out var redacted))
            {
                echo.Add(new BetaRedactedThinkingBlockParam { Data = redacted.Data });
            }
            else if (block.TryPickToolUse(out var toolUse))
            {
                echo.Add(new BetaToolUseBlockParam { ID = toolUse.ID, Name = toolUse.Name, Input = toolUse.Input });
                var arguments = toolUse.Input.ToDictionary(p => p.Key, p => (object?)p.Value);
                var result = await tablegate.CallToolAsync(toolUse.Name, arguments);
                var resultText = string.Join("\n", result.Content.OfType<TextContentBlock>().Select(b => b.Text));
                results.Add(new BetaToolResultBlockParam { ToolUseID = toolUse.ID, Content = resultText, IsError = result.IsError == true });
                calls.Add(new { tool = toolUse.Name, arguments = toolUse.Input, refused = result.IsError == true, result = Short(resultText, 600) });
                Console.WriteLine($"  {toolUse.Name} {JsonSerializer.Serialize(toolUse.Input)}{(result.IsError == true ? "  -> refused" : "")}");
                markdown.Append(CultureInfo.InvariantCulture, $"- `{toolUse.Name}` {Short(JsonSerializer.Serialize(toolUse.Input), 300)}{(result.IsError == true ? $"\n  - refused: {Short(resultText, 300)}" : "")}\n");
            }
        }

        stop = response.StopReason?.Raw() ?? "";
        if (response.StopReason == "refusal" || results.Count == 0)
        {
            break;
        }

        messages.Add(new BetaAssistantMessageParam { Content = echo });
        messages.Add(new BetaUserMessageParam { Content = results });
    }

    Console.WriteLine(answer);
    markdown.Append(CultureInfo.InvariantCulture, $"\n{answer}\n");
    transcripts.Add(new { question, calls, answer, stop_reason = stop });
}

Console.WriteLine();
Console.WriteLine($"Spent about ${spent:0.000} with {model}.");
var resultsDirectory = Path.Combine(Repo.Root, "eval", "results");
await File.WriteAllTextAsync(Path.Combine(resultsDirectory, "claude-demo.json"), JsonSerializer.Serialize(new
{
    model,
    recorded = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture),
    cost_usd = Math.Round(spent, 4),
    conversations = transcripts,
}, new JsonSerializerOptions { WriteIndented = true }));
await File.WriteAllTextAsync(Path.Combine(resultsDirectory, "claude-demo.md"), markdown.ToString());
return 0;

string Arg(string name, string fallback)
{
    var index = Array.IndexOf(args, name);
    return index >= 0 && index + 1 < args.Length ? args[index + 1] : fallback;
}

static string Short(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";
