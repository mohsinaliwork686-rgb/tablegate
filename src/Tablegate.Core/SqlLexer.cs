using System.Text;

namespace Tablegate.Core;

public enum TokenKind
{
    /// <summary>An unquoted word: a keyword or a name, folded to lower case as PostgreSQL does.</summary>
    Word,

    /// <summary>A "quoted identifier", kept exactly as written, without the quotes.</summary>
    QuotedIdentifier,

    /// <summary>A string constant of any kind: 'plain', E'escaped', $tag$dollar quoted$tag$, B'', X'', N''.</summary>
    String,

    Number,

    /// <summary>A positional parameter such as $1.</summary>
    Parameter,

    /// <summary>One of ( ) [ ] , ; . : or the cast operator ::.</summary>
    Punctuation,

    /// <summary>An operator such as =, &lt;&gt;, ||, ~*, -&gt;&gt;.</summary>
    Operator,
}

public readonly record struct Token(TokenKind Kind, string Text, int Position)
{
    public bool IsWord(string word) => Kind == TokenKind.Word && Text == word;

    public bool IsPunctuation(string text) => Kind == TokenKind.Punctuation && Text == text;

    public override string ToString() => $"{Kind} {Text} @{Position}";
}

public sealed class SqlLexException(string message, int position) : Exception(message)
{
    public int Position { get; } = position;
}

/// <summary>
/// Splits SQL into tokens the way PostgreSQL does, so that a keyword inside a string, a quoted name
/// or a comment is never mistaken for a keyword. Comments are dropped. Anything it isn't sure about
/// (an unterminated string, a Unicode-escape string, a stray character) is an error, not a guess.
/// </summary>
public static class SqlLexer
{
    private const string OperatorChars = "+-*/<>=~!@#%^&|`?";

    public static IReadOnlyList<Token> Tokenize(string sql)
    {
        ArgumentNullException.ThrowIfNull(sql);
        var tokens = new List<Token>();
        var i = 0;
        while (i < sql.Length)
        {
            var c = sql[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
            }
            else if (c == '-' && Peek(sql, i + 1) == '-')
            {
                while (i < sql.Length && sql[i] != '\n' && sql[i] != '\r')
                {
                    i++;
                }
            }
            else if (c == '/' && Peek(sql, i + 1) == '*')
            {
                i = SkipBlockComment(sql, i);
            }
            else if (c == '\'')
            {
                var start = i;
                tokens.Add(new Token(TokenKind.String, ReadQuoted(sql, ref i, '\'', backslashEscapes: false), start));
            }
            else if (c == '"')
            {
                var start = i;
                var name = ReadQuoted(sql, ref i, '"', backslashEscapes: false);
                if (name.Length == 0)
                {
                    throw new SqlLexException("an empty quoted identifier", start);
                }

                tokens.Add(new Token(TokenKind.QuotedIdentifier, name, start));
            }
            else if (c == '$' && char.IsAsciiDigit(Peek(sql, i + 1)))
            {
                var start = i++;
                while (i < sql.Length && char.IsAsciiDigit(sql[i]))
                {
                    i++;
                }

                tokens.Add(new Token(TokenKind.Parameter, sql[start..i], start));
            }
            else if (c == '$')
            {
                var start = i;
                tokens.Add(new Token(TokenKind.String, ReadDollarQuoted(sql, ref i), start));
            }
            else if (char.IsAsciiDigit(c) || (c == '.' && char.IsAsciiDigit(Peek(sql, i + 1))))
            {
                var start = i;
                tokens.Add(new Token(TokenKind.Number, ReadNumber(sql, ref i), start));
            }
            else if (IsIdentifierStart(c))
            {
                var start = i;
                if (TryReadPrefixedString(sql, ref i, out var text))
                {
                    tokens.Add(new Token(TokenKind.String, text, start));
                    continue;
                }

                while (i < sql.Length && IsIdentifierPart(sql[i]))
                {
                    i++;
                }

                tokens.Add(new Token(TokenKind.Word, sql[start..i].ToLowerInvariant(), start));
            }
            else if (c == ':' && Peek(sql, i + 1) == ':')
            {
                tokens.Add(new Token(TokenKind.Punctuation, "::", i));
                i += 2;
            }
            else if ("()[],;.:".Contains(c, StringComparison.Ordinal))
            {
                tokens.Add(new Token(TokenKind.Punctuation, c.ToString(), i));
                i++;
            }
            else if (OperatorChars.Contains(c, StringComparison.Ordinal))
            {
                var start = i;
                while (i < sql.Length && OperatorChars.Contains(sql[i], StringComparison.Ordinal)
                       && !(sql[i] == '-' && Peek(sql, i + 1) == '-')
                       && !(sql[i] == '/' && Peek(sql, i + 1) == '*'))
                {
                    i++;
                }

                tokens.Add(new Token(TokenKind.Operator, sql[start..i], start));
            }
            else
            {
                throw new SqlLexException($"an unexpected character '{c}'", i);
            }
        }

        return tokens;
    }

    private static char Peek(string sql, int index) => index < sql.Length ? sql[index] : '\0';

    private static bool IsIdentifierStart(char c) => char.IsAsciiLetter(c) || c == '_' || c > 127;

    private static bool IsIdentifierPart(char c) => IsIdentifierStart(c) || char.IsAsciiDigit(c) || c == '$';

    private static int SkipBlockComment(string sql, int i)
    {
        var start = i;
        var depth = 0;
        while (i < sql.Length)
        {
            if (sql[i] == '/' && Peek(sql, i + 1) == '*')
            {
                depth++;
                i += 2;
            }
            else if (sql[i] == '*' && Peek(sql, i + 1) == '/')
            {
                depth--;
                i += 2;
                if (depth == 0)
                {
                    return i;
                }
            }
            else
            {
                i++;
            }
        }

        throw new SqlLexException("an unterminated /* comment", start);
    }

    /// <summary>Reads 'text' or "name" with the quote doubled to escape it; E'' strings also take backslashes.</summary>
    private static string ReadQuoted(string sql, ref int i, char quote, bool backslashEscapes)
    {
        var start = i;
        var text = new StringBuilder();
        i++;
        while (i < sql.Length)
        {
            var c = sql[i];
            if (backslashEscapes && c == '\\' && i + 1 < sql.Length)
            {
                text.Append(sql[i + 1]);
                i += 2;
            }
            else if (c == quote && Peek(sql, i + 1) == quote)
            {
                text.Append(quote);
                i += 2;
            }
            else if (c == quote)
            {
                i++;
                return text.ToString();
            }
            else
            {
                text.Append(c);
                i++;
            }
        }

        throw new SqlLexException(quote == '\'' ? "an unterminated string" : "an unterminated quoted name", start);
    }

    private static string ReadDollarQuoted(string sql, ref int i)
    {
        var start = i;
        var end = i + 1;
        while (end < sql.Length && sql[end] != '$')
        {
            if (!(end == i + 1 ? IsIdentifierStart(sql[end]) : IsIdentifierPart(sql[end]) && sql[end] != '$'))
            {
                throw new SqlLexException("a stray '$'", start);
            }

            end++;
        }

        if (end >= sql.Length)
        {
            throw new SqlLexException("a stray '$'", start);
        }

        var tag = sql[i..(end + 1)];
        var close = sql.IndexOf(tag, end + 1, StringComparison.Ordinal);
        if (close < 0)
        {
            throw new SqlLexException("an unterminated dollar-quoted string", start);
        }

        i = close + tag.Length;
        return sql[(end + 1)..close];
    }

    private static string ReadNumber(string sql, ref int i)
    {
        var start = i;
        while (i < sql.Length && (char.IsAsciiDigit(sql[i]) || sql[i] == '_'))
        {
            i++;
        }

        if (Peek(sql, i) == '.' && Peek(sql, i + 1) != '.')
        {
            i++;
            while (i < sql.Length && (char.IsAsciiDigit(sql[i]) || sql[i] == '_'))
            {
                i++;
            }
        }

        if ((Peek(sql, i) == 'e' || Peek(sql, i) == 'E')
            && (char.IsAsciiDigit(Peek(sql, i + 1))
                || ((Peek(sql, i + 1) == '+' || Peek(sql, i + 1) == '-') && char.IsAsciiDigit(Peek(sql, i + 2)))))
        {
            i += 2;
            while (i < sql.Length && char.IsAsciiDigit(sql[i]))
            {
                i++;
            }
        }

        if (i < sql.Length && IsIdentifierStart(sql[i]))
        {
            throw new SqlLexException("a number run into a word", start);
        }

        return sql[start..i];
    }

    /// <summary>E'...', B'...', X'...', N'...' are strings; U&amp;'...' and U&amp;"..." are refused rather than decoded.</summary>
    private static bool TryReadPrefixedString(string sql, ref int i, out string text)
    {
        text = "";
        var prefix = char.ToLowerInvariant(sql[i]);
        if (prefix == 'u' && Peek(sql, i + 1) == '&' && (Peek(sql, i + 2) == '\'' || Peek(sql, i + 2) == '"'))
        {
            throw new SqlLexException("a Unicode-escape string, which tablegate doesn't read", i);
        }

        if (Peek(sql, i + 1) != '\'' || prefix is not ('e' or 'b' or 'x' or 'n'))
        {
            return false;
        }

        i++;
        text = ReadQuoted(sql, ref i, '\'', backslashEscapes: prefix == 'e');
        return true;
    }
}
