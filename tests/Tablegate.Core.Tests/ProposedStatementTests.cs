using Tablegate.Core;

namespace Tablegate.Core.Tests;

public class ProposedStatementTests
{
    [Theory]
    [InlineData("UPDATE repairs SET status = 'collected' WHERE repair_id = 412", "UPDATE")]
    [InlineData("delete from orders where order_id = 7;", "DELETE")]
    [InlineData("WITH x AS (SELECT 1) INSERT INTO t SELECT * FROM x", "INSERT")]
    [InlineData("ALTER TABLE parts ADD COLUMN colour text", "ALTER")]
    public void Names_the_kind_of_statement(string sql, string kind)
    {
        var statement = ProposedStatement.Read(sql);
        Assert.Null(statement.Problem);
        Assert.Equal(kind, statement.Kind);
    }

    [Fact]
    public void No_sql_is_fine() => Assert.Equal(new ProposedStatement(null, null), ProposedStatement.Read(null));

    [Fact]
    public void One_statement_at_a_time()
    {
        Assert.NotNull(ProposedStatement.Read("UPDATE a SET b = 1; DELETE FROM c").Problem);
        Assert.Null(ProposedStatement.Read("UPDATE a SET b = ';'; ").Problem);
    }

    [Fact]
    public void Unreadable_sql_is_a_problem() => Assert.NotNull(ProposedStatement.Read("UPDATE a SET b = 'open").Problem);
}
