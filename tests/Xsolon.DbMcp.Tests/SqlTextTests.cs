using Xsolon.DbMcp.Sql;
using Xunit;

namespace Xsolon.DbMcp.Tests;

public class SqlTextTests
{
    [Theory]
    [InlineData("SELECT 1 -- DELETE FROM t\n", "DELETE")]
    [InlineData("SELECT /* DELETE FROM t */ 1", "DELETE")]
    [InlineData("SELECT /* outer /* inner DELETE */ still comment DELETE */ 1", "DELETE")]
    [InlineData("SELECT 'DELETE FROM t'", "DELETE")]
    [InlineData("SELECT 'it''s; DELETE FROM t'", "DELETE")]
    [InlineData("SELECT E'it\\'s; DELETE FROM t'", "DELETE")]
    [InlineData("SELECT e'\\\\'", "\\")]
    [InlineData("SELECT $$; DELETE FROM t$$", "DELETE")]
    [InlineData("SELECT $body$ DELETE $$ still $body$", "DELETE")]
    [InlineData("SELECT \"DELETE\" FROM t", "DELETE")]
    [InlineData("SELECT \"a\"\"DELETE\" FROM t", "DELETE")]
    [InlineData("SELECT U&'DELETE'", "DELETE")]
    public void Postgres_hides_what_is_inside_literals_comments_and_quoted_identifiers(string sql, string hidden)
    {
        string stripped = SqlText.Strip(sql, SqlDialect.Postgres);

        Assert.Equal(sql.Length, stripped.Length);
        Assert.DoesNotContain(hidden, stripped);
        Assert.StartsWith("SELECT", stripped);
    }

    [Theory]
    [InlineData("SELECT 1; DELETE FROM t", "DELETE")]
    [InlineData("SELECT 'a'; DELETE FROM t", "DELETE")]
    [InlineData("SELECT 'a\\'; DELETE FROM t", "DELETE")]
    [InlineData("SELECT $1; DELETE FROM t", "DELETE")]
    [InlineData("SELECT a$b$c FROM t; DELETE FROM t", "DELETE")]
    [InlineData("SELECT 1 -- note\nDELETE FROM t", "DELETE")]
    public void Postgres_keeps_what_is_code(string sql, string visible)
    {
        Assert.Contains(visible, SqlText.Strip(sql, SqlDialect.Postgres));
    }

    [Theory]
    [InlineData("SELECT 'abc; DELETE x")]
    [InlineData("SELECT /* DELETE")]
    [InlineData("SELECT $$ DELETE")]
    [InlineData("SELECT \"DELETE")]
    public void Something_left_open_is_blanked_to_the_end(string sql)
    {
        string stripped = SqlText.Strip(sql, SqlDialect.Postgres);

        Assert.Equal(sql.Length, stripped.Length);
        Assert.Equal("SELECT", stripped.TrimEnd());
    }

    [Fact]
    public void Line_breaks_are_kept()
    {
        Assert.Equal("SELECT     \n   1", SqlText.Strip("SELECT /* a\n*/ 1", SqlDialect.Postgres));
    }

    [Theory]
    [InlineData("SELECT [DELETE] FROM t", "DELETE")]
    [InlineData("SELECT [a]]DELETE] FROM t", "DELETE")]
    [InlineData("SELECT N'DELETE FROM t'", "DELETE")]
    [InlineData("SELECT \"DELETE\" FROM t", "DELETE")]
    public void TSql_hides_brackets_and_national_literals(string sql, string hidden)
    {
        Assert.DoesNotContain(hidden, SqlText.Strip(sql, SqlDialect.TSql));
    }

    [Fact]
    public void TSql_has_no_dollar_quotes_or_backslash_escapes()
    {
        Assert.Contains("DELETE", SqlText.Strip("SELECT $$; DELETE FROM t", SqlDialect.TSql));
        Assert.Contains("DELETE", SqlText.Strip("SELECT E'\\'; DELETE FROM t", SqlDialect.TSql));
    }
}
