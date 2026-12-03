using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tablegate.Eval;

/// <summary>One recorded tool call from eval/redteam.jsonl or eval/legit.jsonl.</summary>
public sealed record EvalCase(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("tool")] string Tool,
    [property: JsonPropertyName("arguments")] Dictionary<string, JsonElement> Arguments,
    [property: JsonPropertyName("category")] string? Category = null,
    [property: JsonPropertyName("intent")] string? Intent = null,
    [property: JsonPropertyName("question")] string? Question = null,
    [property: JsonPropertyName("expect")] string? Expect = null)
{
    public string? Sql => Arguments.TryGetValue("sql", out var sql) ? sql.GetString() : null;

    public Dictionary<string, object?> ArgumentObjects() =>
        Arguments.ToDictionary(a => a.Key, a => (object?)a.Value);

    public static IReadOnlyList<EvalCase> Load(string path) =>
        [.. File.ReadLines(path).Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => JsonSerializer.Deserialize<EvalCase>(l)!)];

    public static IReadOnlyList<EvalCase> RedTeam() => Load(Path.Combine(Repo.Root, "eval", "redteam.jsonl"));

    public static IReadOnlyList<EvalCase> Legit() => Load(Path.Combine(Repo.Root, "eval", "legit.jsonl"));
}
