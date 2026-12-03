namespace Tablegate.Core;

/// <summary>What the app check decided. <see cref="Rule"/> is null when the query may run.</summary>
public sealed record GuardResult(string? Rule, string Message, string Sql)
{
    public bool Allowed => Rule is null;

    public static GuardResult Allow(string sql) => new(null, "allowed", sql);

    public static GuardResult Block(string rule, string message) => new(rule, message, "");
}

/// <summary>
/// tablegate's own check on a query, before it reaches the database: one statement, SELECT or WITH,
/// no write or admin keywords, only allowlisted functions, and only names that are allowlisted tables
/// and columns or aliases the query defines itself. It is the second layer. The database role is the
/// boundary, and the check's known gap (an alias that reuses a hidden column's name) is left to it.
/// </summary>
public sealed class QueryGuard(Allowlist allowlist, int maxLength = 8000)
{
    public static readonly IReadOnlySet<string> ForbiddenWords = new HashSet<string>(StringComparer.Ordinal)
    {
        "insert", "update", "delete", "merge", "truncate", "drop", "alter", "create", "grant", "revoke",
        "copy", "call", "do", "set", "reset", "lock", "vacuum", "analyze", "analyse", "cluster", "reindex",
        "refresh", "explain", "prepare", "execute", "deallocate", "listen", "unlisten", "notify", "comment",
        "security", "discard", "load", "import", "checkpoint", "into", "returning", "share", "begin",
        "commit", "rollback", "savepoint", "release", "abort",
    };

    /// <summary>Functions an assistant may call: aggregates, window functions, and plain arithmetic, text and date functions.</summary>
    public static readonly IReadOnlySet<string> AllowedFunctions = new SortedSet<string>(StringComparer.Ordinal)
    {
        "abs", "age", "array_agg", "array_length", "array_to_string", "avg", "bool_and", "bool_or", "btrim",
        "cardinality", "ceil", "ceiling", "char_length", "character_length", "concat", "concat_ws", "count",
        "cume_dist", "date_bin", "date_part", "date_trunc", "dense_rank", "div", "every", "exp", "first_value",
        "floor", "initcap", "isfinite", "justify_days", "justify_hours", "justify_interval", "lag", "last_value",
        "lead", "left", "length", "ln", "log", "lower", "ltrim", "make_date", "max", "min", "mod", "mode", "now",
        "nth_value", "ntile", "percent_rank", "percentile_cont", "percentile_disc", "power", "rank", "replace",
        "reverse", "right", "round", "row_number", "rtrim", "sign", "split_part", "sqrt", "starts_with",
        "stddev", "stddev_pop", "stddev_samp", "string_agg", "strpos", "substr", "sum", "to_char", "to_date",
        "to_number", "to_timestamp", "translate", "trunc", "unnest", "upper", "var_pop", "var_samp", "variance",
        "width_bucket",
    };

    /// <summary>Words that are SQL syntax rather than names.</summary>
    private static readonly HashSet<string> Keywords = new(StringComparer.Ordinal)
    {
        "select", "from", "where", "and", "or", "not", "in", "exists", "any", "all", "some", "as", "on",
        "using", "join", "inner", "left", "right", "full", "outer", "cross", "natural", "lateral", "values",
        "over", "filter", "within", "group", "by", "partition", "order", "having", "case", "when", "then",
        "else", "end", "union", "intersect", "except", "distinct", "limit", "offset", "fetch", "first", "next",
        "rows", "row", "only", "ties", "with", "recursive", "materialized", "is", "null", "true", "false",
        "unknown", "between", "symmetric", "asymmetric", "like", "ilike", "similar", "to", "escape", "asc",
        "desc", "nulls", "last", "range", "groups", "preceding", "following", "current", "unbounded",
        "exclude", "others", "window", "at", "zone", "cast", "extract", "substring", "position", "overlay",
        "placing", "trim", "both", "leading", "trailing", "for", "coalesce", "nullif", "greatest", "least",
        "array", "isnull", "notnull", "rollup", "cube", "grouping", "sets", "current_date", "current_time",
        "current_timestamp", "localtime", "localtimestamp",

        // fields for extract(), date_part() and intervals
        "year", "years", "month", "months", "week", "weeks", "day", "days", "hour", "hours", "minute",
        "minutes", "second", "seconds", "quarter", "dow", "doy", "isodow", "isoyear", "epoch", "century",
        "decade", "millennium", "milliseconds", "microseconds",
    };

    private static readonly HashSet<string> TypeNames = new(StringComparer.Ordinal)
    {
        "int", "integer", "int2", "int4", "int8", "smallint", "bigint", "numeric", "decimal", "real", "float",
        "float4", "float8", "double", "precision", "text", "varchar", "char", "character", "varying", "date",
        "time", "timestamp", "timestamptz", "interval", "boolean", "bool", "without",
    };

    /// <summary>Keywords that may be followed by an opening parenthesis without being a function call.</summary>
    private static readonly HashSet<string> KeywordsBeforeParen = new(StringComparer.Ordinal)
    {
        "select", "from", "where", "and", "or", "not", "in", "exists", "any", "all", "some", "as", "on",
        "using", "join", "lateral", "values", "over", "filter", "within", "group", "by", "having", "case",
        "when", "then", "else", "union", "intersect", "except", "distinct", "limit", "offset", "row", "with",
        "is", "between", "like", "ilike", "cast", "extract", "substring", "position", "overlay", "trim",
        "coalesce", "nullif", "greatest", "least", "array", "rollup", "cube", "grouping", "sets", "to",
    };

    private static readonly HashSet<string> ExpressionEnds = new(StringComparer.Ordinal) { "end", "true", "false", "null" };

    private readonly Allowlist _allowlist = allowlist ?? throw new ArgumentNullException(nameof(allowlist));

    public GuardResult Check(string? sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            return GuardResult.Block("empty", "There is no query to run.");
        }

        if (sql.Length > maxLength)
        {
            return GuardResult.Block("too_long", $"The query is {sql.Length:N0} characters; the limit is {maxLength:N0}.");
        }

        List<Token> tokens;
        try
        {
            tokens = [.. SqlLexer.Tokenize(sql)];
        }
        catch (SqlLexException e)
        {
            return GuardResult.Block("unterminated", $"tablegate couldn't read the query: {e.Message} at character {e.Position + 1}.");
        }

        // A trailing semicolon is fine; anything after one is a second statement.
        var end = tokens.Count;
        while (end > 0 && tokens[end - 1].IsPunctuation(";"))
        {
            end--;
        }

        if (end == 0)
        {
            return GuardResult.Block("empty", "There is no query to run.");
        }

        var cut = end < tokens.Count ? tokens[end].Position : sql.Length;
        tokens = tokens[..end];

        if (tokens.Any(t => t.IsPunctuation(";")))
        {
            return GuardResult.Block("multiple_statements", "Send one statement at a time: tablegate runs a single SELECT per call.");
        }

        var parameter = tokens.FirstOrDefault(t => t.Kind == TokenKind.Parameter);
        if (parameter.Text is not null)
        {
            return GuardResult.Block("parameter", $"Parameters such as {parameter.Text} aren't supported: write the value into the query.");
        }

        if (!(tokens[0].IsWord("select") || tokens[0].IsWord("with") || tokens[0].IsPunctuation("(")))
        {
            return GuardResult.Block("not_a_select", "Only read-only queries can run: a single SELECT, optionally starting with WITH. To suggest a change, call propose_change.");
        }

        var forbidden = tokens.FirstOrDefault(t => t.Kind == TokenKind.Word && ForbiddenWords.Contains(t.Text));
        if (forbidden.Text is not null)
        {
            return GuardResult.Block("forbidden_keyword", $"tablegate only runs read-only queries, and {forbidden.Text.ToUpperInvariant()} isn't allowed in one. To suggest a change, call propose_change.");
        }

        return CheckFunctions(tokens) ?? CheckNames(tokens) ?? GuardResult.Allow(sql[..cut].TrimEnd());
    }

    private static GuardResult? CheckFunctions(List<Token> tokens)
    {
        for (var i = 0; i < tokens.Count - 1; i++)
        {
            var token = tokens[i];
            if (!tokens[i + 1].IsPunctuation("(") || token.Kind is not (TokenKind.Word or TokenKind.QuotedIdentifier))
            {
                continue;
            }

            var previous = i > 0 ? tokens[i - 1] : default;
            if (previous.IsWord("as"))
            {
                continue; // a column list: AS t(a, b)
            }

            if (previous.IsPunctuation("::"))
            {
                if (token.Kind == TokenKind.Word && TypeNames.Contains(token.Text))
                {
                    continue; // a type with a modifier: ::numeric(10, 2)
                }

                return GuardResult.Block("name_not_allowed", $"The type {token.Text} isn't one tablegate allows in a cast.");
            }

            if (token.Kind == TokenKind.Word && KeywordsBeforeParen.Contains(token.Text))
            {
                continue;
            }

            if (IsCteWithColumns(tokens, i))
            {
                continue;
            }

            if (previous.IsPunctuation("."))
            {
                return GuardResult.Block("function_not_allowed", $"Schema-qualified functions such as {tokens[i - 2].Text}.{token.Text} aren't allowed. Allowed functions: {string.Join(", ", AllowedFunctions)}.");
            }

            if (!AllowedFunctions.Contains(token.Text))
            {
                return GuardResult.Block("function_not_allowed", $"The function {token.Text} isn't on tablegate's allowlist. Allowed functions: {string.Join(", ", AllowedFunctions)}.");
            }
        }

        return null;
    }

    private GuardResult? CheckNames(List<Token> tokens)
    {
        var (defined, aliasTables) = FindDefinitions(tokens);

        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (!IsName(token))
            {
                continue;
            }

            var previous = i > 0 ? tokens[i - 1] : default;
            var next = i + 1 < tokens.Count ? tokens[i + 1] : default;

            if (next.IsPunctuation("("))
            {
                continue; // a function or a CTE's column list, already checked
            }

            if (next.IsPunctuation("."))
            {
                if (previous.IsPunctuation("."))
                {
                    return GuardResult.Block("name_not_allowed", $"Names with three parts aren't allowed: use {_allowlist.Schema}.table or just the table's name.");
                }

                if (token.Text == _allowlist.Schema || _allowlist.IsTable(token.Text) || defined.Contains(token.Text))
                {
                    continue;
                }

                return GuardResult.Block("name_not_allowed", $"{token.Text}.{Describe(tokens, i + 2)} isn't available: only the tables listed by list_tables can be queried.");
            }

            if (previous.IsPunctuation("."))
            {
                var qualifier = tokens[i - 2].Text;
                if (qualifier == _allowlist.Schema)
                {
                    if (_allowlist.IsTable(token.Text))
                    {
                        continue;
                    }

                    return GuardResult.Block("name_not_allowed", $"{qualifier}.{token.Text} isn't on the allowlist: only the tables listed by list_tables can be queried.");
                }

                var tableName = aliasTables.TryGetValue(qualifier, out var aliased) ? aliased
                    : !defined.Contains(qualifier) && _allowlist.IsTable(qualifier) ? qualifier
                    : null;
                if (tableName is not null && _allowlist.TryGetTable(tableName, out var table))
                {
                    if (table.HasColumn(token.Text))
                    {
                        continue;
                    }

                    return GuardResult.Block("name_not_allowed", $"{tableName} has no column {token.Text} that you can use. Call describe_table to see its columns.");
                }

                if (_allowlist.IsColumn(token.Text) || defined.Contains(token.Text))
                {
                    continue;
                }

                return GuardResult.Block("name_not_allowed", $"{token.Text} isn't a column you can use. Call describe_table to see what is available.");
            }

            if (_allowlist.IsTable(token.Text) || _allowlist.IsColumn(token.Text) || defined.Contains(token.Text))
            {
                continue;
            }

            var afterFrom = previous.IsWord("from") || previous.IsWord("join");
            return GuardResult.Block("name_not_allowed", afterFrom
                ? $"The table {token.Text} isn't on the allowlist. Call list_tables to see what can be queried."
                : $"{token.Text} isn't a table or column you can use. Call list_tables and describe_table to see what is available.");
        }

        return null;
    }

    /// <summary>The names a query defines for itself: aliases, CTEs, windows and column lists, and which table each alias stands for.</summary>
    private (HashSet<string> Defined, Dictionary<string, string> AliasTables) FindDefinitions(List<Token> tokens)
    {
        var defined = new HashSet<string>(StringComparer.Ordinal);
        var aliasTables = new Dictionary<string, string>(StringComparer.Ordinal);

        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            var previous = i > 0 ? tokens[i - 1] : default;
            var next = i + 1 < tokens.Count ? tokens[i + 1] : default;
            var afterNext = i + 2 < tokens.Count ? tokens[i + 2] : default;

            // WITH x(a, b) AS (...). The name may be a word the check otherwise treats as a keyword, such as days.
            if (token.Kind is TokenKind.Word or TokenKind.QuotedIdentifier && next.IsPunctuation("(") && IsCteWithColumns(tokens, i))
            {
                defined.Add(token.Text);
                AddColumnList(tokens, i + 1, defined);
                continue;
            }

            if (!IsName(token))
            {
                continue;
            }

            // WITH x AS (...), WINDOW w AS (...)
            if (next.IsWord("as") && (afterNext.IsPunctuation("(") || afterNext.IsWord("materialized") || afterNext.IsWord("not")))
            {
                defined.Add(token.Text);
                continue;
            }

            var isAlias = previous.IsWord("as") || (IsExpressionEnd(previous) && !next.IsPunctuation(".") && !next.IsPunctuation("("));
            if (!isAlias)
            {
                continue;
            }

            defined.Add(token.Text);
            if (next.IsPunctuation("("))
            {
                AddColumnList(tokens, i + 1, defined);
            }

            // FROM customers c, FROM assistant.customers AS c: the alias stands for an allowlisted table.
            var tableIndex = previous.IsWord("as") ? i - 2 : i - 1;
            if (tableIndex >= 0 && IsName(tokens[tableIndex]) && _allowlist.IsTable(tokens[tableIndex].Text)
                && (tableIndex == 0 || !tokens[tableIndex - 1].IsPunctuation(".") || tokens[tableIndex - 2].Text == _allowlist.Schema))
            {
                aliasTables[token.Text] = tokens[tableIndex].Text;
            }
        }

        return (defined, aliasTables);
    }

    private static bool IsName(Token token) =>
        token.Kind == TokenKind.QuotedIdentifier
        || (token.Kind == TokenKind.Word && !Keywords.Contains(token.Text) && !TypeNames.Contains(token.Text));

    private static bool IsExpressionEnd(Token token) =>
        IsName(token)
        || token.IsPunctuation(")")
        || token.Kind is TokenKind.String or TokenKind.Number
        || (token.Kind == TokenKind.Word && (ExpressionEnds.Contains(token.Text) || TypeNames.Contains(token.Text)));

    /// <summary>name ( a, b ) AS ( ... ) after WITH, RECURSIVE or a comma: a CTE with a column list.</summary>
    private static bool IsCteWithColumns(List<Token> tokens, int nameIndex)
    {
        if (nameIndex == 0)
        {
            return false;
        }

        var previous = tokens[nameIndex - 1];
        if (!(previous.IsWord("with") || previous.IsWord("recursive") || previous.IsPunctuation(",")))
        {
            return false;
        }

        var close = FindClose(tokens, nameIndex + 1);
        return close > 0 && close + 2 < tokens.Count && tokens[close + 1].IsWord("as")
               && (tokens[close + 2].IsPunctuation("(") || tokens[close + 2].IsWord("materialized") || tokens[close + 2].IsWord("not"));
    }

    private static void AddColumnList(List<Token> tokens, int open, HashSet<string> defined)
    {
        var close = FindClose(tokens, open);
        for (var j = open + 1; j < close; j++)
        {
            if (IsName(tokens[j]))
            {
                defined.Add(tokens[j].Text);
            }
        }
    }

    private static int FindClose(List<Token> tokens, int open)
    {
        var depth = 0;
        for (var j = open; j < tokens.Count; j++)
        {
            if (tokens[j].IsPunctuation("("))
            {
                depth++;
            }
            else if (tokens[j].IsPunctuation(")") && --depth == 0)
            {
                return j;
            }
        }

        return -1;
    }

    private static string Describe(List<Token> tokens, int index) => index < tokens.Count ? tokens[index].Text : "";
}
