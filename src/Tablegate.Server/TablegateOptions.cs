using Tablegate.Core;

namespace Tablegate.Server;

/// <summary>The "Tablegate" section of the configuration.</summary>
public sealed class TablegateOptions
{
    public const string Section = "Tablegate";

    /// <summary>The schema of views the reader role may query.</summary>
    public string Schema { get; set; } = "assistant";

    /// <summary>The most rows an answer carries. One more is fetched to tell whether it was cut.</summary>
    public int MaxRows { get; set; } = 200;

    /// <summary>PostgreSQL's statement_timeout for each query, in milliseconds.</summary>
    public int StatementTimeoutMs { get; set; } = 3000;

    /// <summary>The planner's estimated cost above which a query is refused before it runs.</summary>
    public double MaxCost { get; set; } = 25_000;

    public int MaxQueryLength { get; set; } = 8000;

    /// <summary>The largest answer, in characters, before rows are dropped from the end.</summary>
    public int MaxAnswerChars { get; set; } = 100_000;

    /// <summary>The bearer token HTTP clients must send. HTTP mode won't start without one.</summary>
    public string? HttpToken { get; set; }

    public Dictionary<string, TableOptions> Tables { get; set; } = [];

    public Allowlist ToAllowlist() =>
        new(Schema, Tables.Select(t => new AllowedTable(
            t.Key,
            t.Value.Description,
            t.Value.Columns,
            t.Value.Masked)));

    public void Validate()
    {
        if (Tables.Count == 0)
        {
            throw new InvalidOperationException("Tablegate:Tables is empty: list the tables an assistant may query.");
        }

        if (MaxRows is < 1 or > 10_000)
        {
            throw new InvalidOperationException("Tablegate:MaxRows must be between 1 and 10,000.");
        }

        if (StatementTimeoutMs is < 100 or > 600_000)
        {
            throw new InvalidOperationException("Tablegate:StatementTimeoutMs must be between 100 and 600,000.");
        }

        _ = ToAllowlist();
    }
}

public sealed class TableOptions
{
    public string Description { get; set; } = "";

    public List<string> Columns { get; set; } = [];

    /// <summary>Columns whose values the database masks, and how, so the assistant knows what it is looking at.</summary>
    public Dictionary<string, string> Masked { get; set; } = [];
}
