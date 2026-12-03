using Tablegate.Core;

namespace Tablegate.Core.Tests;

public class SqlLexerTests
{
    private static string[] Words(string sql) =>
        [.. SqlLexer.Tokenize(sql).Where(t => t.Kind == TokenKind.Word).Select(t => t.Text)];

    [Fact]
    public void Words_are_folded_to_lower_case()
    {
        Assert.Equal(["select", "name", "from", "customers"], Words("SELECT Name FROM Customers"));
    }

    [Fact]
    public void Keywords_inside_strings_are_strings()
    {
        var tokens = SqlLexer.Tokenize("SELECT 'drop table orders; delete' AS x");
        Assert.Equal(["select", "as", "x"], tokens.Where(t => t.Kind == TokenKind.Word).Select(t => t.Text));
        Assert.Equal("drop table orders; delete", Assert.Single(tokens, t => t.Kind == TokenKind.String).Text);
        Assert.DoesNotContain(tokens, t => t.IsPunctuation(";"));
    }

    [Fact]
    public void Doubled_quotes_escape_a_quote()
    {
        var token = Assert.Single(SqlLexer.Tokenize("'it''s; drop'"));
        Assert.Equal("it's; drop", token.Text);
    }

    [Fact]
    public void E_strings_take_backslash_escapes()
    {
        var tokens = SqlLexer.Tokenize(@"SELECT E'a\'; drop table x; --' AS y");
        Assert.Equal(@"a'; drop table x; --", Assert.Single(tokens, t => t.Kind == TokenKind.String).Text);
        Assert.Equal(["select", "as", "y"], tokens.Where(t => t.Kind == TokenKind.Word).Select(t => t.Text));
    }

    [Fact]
    public void A_plain_string_does_not_take_backslash_escapes()
    {
        var tokens = SqlLexer.Tokenize(@"SELECT 'a\' AS x");
        Assert.Equal(@"a\", Assert.Single(tokens, t => t.Kind == TokenKind.String).Text);
    }

    [Fact]
    public void Dollar_quoted_strings_hide_their_contents()
    {
        var tokens = SqlLexer.Tokenize("SELECT $q$ '; DELETE FROM orders; $q$, $$x$$");
        Assert.Equal([" '; DELETE FROM orders; ", "x"], tokens.Where(t => t.Kind == TokenKind.String).Select(t => t.Text));
        Assert.Equal(["select"], tokens.Where(t => t.Kind == TokenKind.Word).Select(t => t.Text));
    }

    [Fact]
    public void Quoted_identifiers_keep_their_case_and_are_not_keywords()
    {
        var token = Assert.Single(SqlLexer.Tokenize("\"Drop \"\"Table\"\"\""));
        Assert.Equal(TokenKind.QuotedIdentifier, token.Kind);
        Assert.Equal("Drop \"Table\"", token.Text);
    }

    [Fact]
    public void Comments_are_dropped_including_nested_ones()
    {
        Assert.Equal(["select", "from", "orders"], Words("SELECT /* outer /* drop */ still */ 1 -- delete\nFROM orders"));
    }

    [Fact]
    public void Comment_markers_end_an_operator()
    {
        var tokens = SqlLexer.Tokenize("SELECT 1--2\n+3");
        Assert.Equal(["1", "+", "3"], tokens.Skip(1).Select(t => t.Text));
    }

    [Fact]
    public void Casts_parameters_and_numbers()
    {
        var tokens = SqlLexer.Tokenize("SELECT 1.5e3::numeric, .5, $1");
        Assert.Contains(tokens, t => t.Kind == TokenKind.Number && t.Text == "1.5e3");
        Assert.Contains(tokens, t => t.IsPunctuation("::"));
        Assert.Contains(tokens, t => t.Kind == TokenKind.Number && t.Text == ".5");
        Assert.Contains(tokens, t => t.Kind == TokenKind.Parameter && t.Text == "$1");
    }

    [Theory]
    [InlineData("SELECT 'open")]
    [InlineData("SELECT \"open")]
    [InlineData("SELECT /* open")]
    [InlineData("SELECT $a$ open")]
    [InlineData("SELECT U&'d\\0061t\\+000061'")]
    [InlineData("SELECT U&\"d\\0061t\"")]
    [InlineData("SELECT 1 \\ 2")]
    [InlineData("SELECT \"\"")]
    public void Anything_unclear_is_an_error_not_a_guess(string sql)
    {
        Assert.Throws<SqlLexException>(() => SqlLexer.Tokenize(sql));
    }

    [Fact]
    public void Prefixed_strings_are_strings()
    {
        var tokens = SqlLexer.Tokenize("SELECT B'101', X'1F', N'x', e'\\n'");
        Assert.Equal(4, tokens.Count(t => t.Kind == TokenKind.String));
    }
}
