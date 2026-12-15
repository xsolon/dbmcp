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

    // What follows pins each engine's own lexer, as Postgres 19 and SQL Server 2025 read these texts. Text that reads as
    // one statement here and as several on the server gets past the read check.

    /// <summary>Both engines end a -- comment at CR as at LF, and at nothing else: not at VT, FF, NEL, LS or PS.</summary>
    [Theory]
    [InlineData("\n")]
    [InlineData("\r")]
    [InlineData("\r\n")]
    public void A_line_comment_ends_at_CR_or_LF(string lineBreak)
    {
        string sql = "SELECT 1 --" + lineBreak + "; COMMIT";

        Assert.Contains("; COMMIT", SqlText.Strip(sql, SqlDialect.Postgres));
        Assert.Contains("; COMMIT", SqlText.Strip(sql, SqlDialect.TSql));
        Assert.Equal(sql.Length, SqlText.Strip(sql, SqlDialect.Postgres).Length);
    }

    [Theory]
    [InlineData("\v")]
    [InlineData("\f")]
    [InlineData("\u0085")]
    [InlineData("\u2028")]
    [InlineData("\u2029")]
    public void A_line_comment_runs_on_past_other_breaks(string other)
    {
        string sql = "SELECT 1 --" + other + "; COMMIT";

        Assert.DoesNotContain("COMMIT", SqlText.Strip(sql, SqlDialect.Postgres));
        Assert.DoesNotContain("COMMIT", SqlText.Strip(sql, SqlDialect.TSql));
    }

    /// <summary>
    /// Postgres continues a string constant across white space that holds a line break, and an E'…' keeps its
    /// backslash escapes in every segment. So in E'a' LF '\'' the second segment is an escaped quote and the rest is
    /// code.
    /// </summary>
    [Theory]
    [InlineData("SELECT E'a'\n'\\''; COMMIT; --'")]
    [InlineData("SELECT e'a'\n'\\''; COMMIT; --'")]
    [InlineData("SELECT E'a'\r'\\''; COMMIT; --'")]
    [InlineData("SELECT E'a'\r\n  \t'\\''; COMMIT; --'")]
    [InlineData("SELECT E'a' -- note\n'\\''; COMMIT; --'")]
    [InlineData("SELECT E'a'\n-- note\n  '\\''; COMMIT; --'")]
    [InlineData("SELECT E'a'\v\n'\\''; COMMIT; --'")]
    [InlineData("SELECT E'a'\n\f'\\''; COMMIT; --'")]
    [InlineData("SELECT E'a'\n'b'\n'\\''; COMMIT; --'")]
    [InlineData("SELECT E'\\''\n'\\''; COMMIT; --'")]
    public void Postgres_an_escape_string_keeps_its_escapes_across_a_continuation(string sql)
    {
        string stripped = SqlText.Strip(sql, SqlDialect.Postgres);

        Assert.Contains("; COMMIT;", stripped);
        Assert.Equal(sql.Length, stripped.Length);
    }

    /// <summary>No line break, or a block comment between the segments, is no continuation. The second quote starts a
    /// plain string, as on the server (which then refuses the two constants side by side).</summary>
    [Theory]
    [InlineData("SELECT E'a' '\\''; COMMIT; --'")]
    [InlineData("SELECT E'a'\n/* c */'\\''; COMMIT; --'")]
    [InlineData("SELECT E'a' -- note'\\''; COMMIT; --'")]
    [InlineData("SELECT 'a'\n'\\''; COMMIT; --'")]
    public void Postgres_what_is_no_continuation_reads_as_a_new_string(string sql)
    {
        Assert.DoesNotContain("COMMIT", SqlText.Strip(sql, SqlDialect.Postgres));
    }

    /// <summary>Only a bare quote continues a string. E'…' after a plain string's line break is an escape string of its
    /// own, and here it ends before COMMIT.</summary>
    [Fact]
    public void Postgres_an_escape_string_after_a_line_break_is_its_own()
    {
        Assert.Contains("; COMMIT;", SqlText.Strip("SELECT 'a'\nE'\\''; COMMIT; --'", SqlDialect.Postgres));
    }

    /// <summary>In Postgres @ and # are operator characters, so a quote may start right after them, as after <@.</summary>
    [Theory]
    [InlineData("SELECT '{a}'::text[] <@$${'}$$ ; COMMIT; --'")]
    [InlineData("SELECT 1 #$$'$$::int; COMMIT; --'")]
    [InlineData("SELECT @$$'$$::int; COMMIT; --'")]
    [InlineData("SELECT '{a}'::text[] <@E'{\\'}'; COMMIT; --'")]
    [InlineData("SELECT 1 #E'\\'1'::int; COMMIT; --'")]
    [InlineData("SELECT 1 @E'\\''; COMMIT; --'")]
    [InlineData("SELECT 1 #$t$'$t$; COMMIT; --'")]
    public void Postgres_a_quote_may_start_right_after_an_operator(string sql)
    {
        Assert.Contains("; COMMIT;", SqlText.Strip(sql, SqlDialect.Postgres));
    }

    /// <summary>Postgres tags and names take every character past ASCII, not only letters.</summary>
    [Theory]
    [InlineData("SELECT $\u00b7$; COMMIT; $\u00b7$")]
    [InlineData("SELECT $\U0001F600$; COMMIT; $\U0001F600$")]
    [InlineData("SELECT $\u00e9t\u00e9$; COMMIT; $\u00e9t\u00e9$")]
    [InlineData("SELECT $_1$; COMMIT; $_1$")]
    public void Postgres_a_dollar_tag_may_hold_any_character_past_ASCII(string sql)
    {
        Assert.DoesNotContain("COMMIT", SqlText.Strip(sql, SqlDialect.Postgres));
    }

    [Theory]
    [InlineData("SELECT 1 AS a$$; COMMIT; SELECT 1")]
    [InlineData("SELECT 1 AS \u00a0$$; COMMIT; SELECT 1")]
    [InlineData("SELECT 1 AS \u00b7$$; COMMIT; SELECT 1")]
    [InlineData("SELECT $1$; COMMIT; SELECT 1")]
    public void Postgres_a_dollar_in_a_name_or_a_parameter_starts_nothing(string sql)
    {
        Assert.Contains("; COMMIT;", SqlText.Strip(sql, SqlDialect.Postgres));
    }

    [Fact]
    public void Postgres_a_dollar_tag_is_case_sensitive()
    {
        Assert.DoesNotContain("COMMIT", SqlText.Strip("SELECT $A$ $a$; COMMIT; $A$", SqlDialect.Postgres));
    }

    /// <summary>B'…', X'…' and U&amp;'…' end their first segment at a quote and don't double one, then start a plain
    /// string: the same stretch of text as one string with a doubled quote.</summary>
    [Theory]
    [InlineData("SELECT B'1''0'; COMMIT; --'")]
    [InlineData("SELECT X'1''F'; COMMIT; --'")]
    [InlineData("SELECT U&'a''b'; COMMIT; --'")]
    [InlineData("SELECT U&'\\'; COMMIT; --'")]
    [InlineData("SELECT N'a\\'; COMMIT; --'")]
    [InlineData("SELECT B'1'\n'0'; COMMIT")]
    public void Postgres_prefixed_strings_have_no_backslash_escapes(string sql)
    {
        Assert.Contains("; COMMIT", SqlText.Strip(sql, SqlDialect.Postgres));
    }

    /// <summary>A name that ends in E is a name, and the quote after it starts a plain string, which ends at its second
    /// quote.</summary>
    [Theory]
    [InlineData("SELECT xE'\\'; COMMIT; --'")]
    [InlineData("SELECT \u00e9E'\\'; COMMIT; --'")]
    [InlineData("SELECT a$E'\\'; COMMIT; --'")]
    public void Postgres_an_E_inside_a_name_starts_no_escape_string(string sql)
    {
        Assert.Contains("; COMMIT;", SqlText.Strip(sql, SqlDialect.Postgres));
    }

    [Theory]
    [InlineData("SELECT 1 /* a /* b */ ; COMMIT */", false)]
    [InlineData("SELECT 1 /*/ ; COMMIT */", false)]
    [InlineData("SELECT 1 <-- c\n; COMMIT", true)]
    [InlineData("SELECT 1 </* c */; COMMIT", true)]
    public void Postgres_comments_nest_and_start_inside_an_operator(string sql, bool visible)
    {
        Assert.Equal(visible, SqlText.Strip(sql, SqlDialect.Postgres).Contains("COMMIT", System.StringComparison.Ordinal));
    }

    /// <summary>T-SQL: nested block comments, and -- or a quote inside one means nothing.</summary>
    [Theory]
    [InlineData("SELECT 1 /* x /* y */ COMMIT */", false)]
    [InlineData("SELECT 1 /* -- */ COMMIT", true)]
    [InlineData("SELECT 1 /* ' */ COMMIT", true)]
    [InlineData("SELECT 1 -- /*\n COMMIT", true)]
    [InlineData("SELECT 'a\\' COMMIT --'", true)]
    [InlineData("SELECT N'x'' COMMIT --'", false)]
    [InlineData("SELECT 1 AS [a]] COMMIT --]", false)]
    [InlineData("SELECT 1 AS \"a\"\" COMMIT --\"", false)]
    public void TSql_comments_and_quotes_read_as_on_the_server(string sql, bool visible)
    {
        Assert.Equal(visible, SqlText.Strip(sql, SqlDialect.TSql).Contains("COMMIT", System.StringComparison.Ordinal));
    }

    [Theory]
    [InlineData('a', true, true)]
    [InlineData('Z', true, true)]
    [InlineData('7', true, true)]
    [InlineData('_', true, true)]
    [InlineData('$', true, true)]
    [InlineData('#', false, true)]
    [InlineData('@', false, true)]
    [InlineData('\u00e9', true, true)]
    [InlineData('\u00b7', true, false)]
    [InlineData('\u00a0', true, false)]
    [InlineData('<', false, false)]
    [InlineData(' ', false, false)]
    public void Identifier_characters_differ_by_dialect(char ch, bool postgres, bool tsql)
    {
        Assert.Equal(postgres, SqlText.IsIdentifierChar(ch, SqlDialect.Postgres));
        Assert.Equal(tsql, SqlText.IsIdentifierChar(ch, SqlDialect.TSql));
    }
}
