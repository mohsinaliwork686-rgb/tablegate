namespace Tablegate.Core;

/// <summary>What a proposed change's SQL is, read without running it: one statement, and which kind.</summary>
public sealed record ProposedStatement(string? Kind, string? Problem)
{
    public static ProposedStatement Read(string? sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            return new ProposedStatement(null, null);
        }

        IReadOnlyList<Token> tokens;
        try
        {
            tokens = SqlLexer.Tokenize(sql);
        }
        catch (SqlLexException e)
        {
            return new ProposedStatement(null, $"tablegate couldn't read the SQL: {e.Message}.");
        }

        var statements = tokens.Where(t => !t.IsPunctuation(";")).Any() ? 1 + CountInnerSemicolons(tokens) : 0;
        if (statements == 0)
        {
            return new ProposedStatement(null, null);
        }

        if (statements > 1)
        {
            return new ProposedStatement(null, "Propose one statement at a time, so each can be approved or rejected on its own.");
        }

        var first = tokens.First(t => !t.IsPunctuation(";"));
        var kind = first.Kind == TokenKind.Word ? first.Text : "other";
        if (kind == "with")
        {
            kind = tokens.FirstOrDefault(t => t.Kind == TokenKind.Word && t.Text is "insert" or "update" or "delete" or "merge").Text ?? "with";
        }

        return new ProposedStatement(kind.ToUpperInvariant(), null);
    }

    private static int CountInnerSemicolons(IReadOnlyList<Token> tokens)
    {
        var end = tokens.Count;
        while (end > 0 && tokens[end - 1].IsPunctuation(";"))
        {
            end--;
        }

        var start = 0;
        while (start < end && tokens[start].IsPunctuation(";"))
        {
            start++;
        }

        return tokens.Skip(start).Take(end - start).Count(t => t.IsPunctuation(";"));
    }
}
