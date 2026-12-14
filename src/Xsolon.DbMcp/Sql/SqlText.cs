using System;

namespace Xsolon.DbMcp.Sql;

internal enum SqlDialect
{
    Postgres,
    TSql,
}

/// <summary>
/// Blanks out what a keyword search must not look into: comments, string literals and quoted identifiers. The result
/// has the same length as the input, so a position in it is the same position in the original text.
/// </summary>
/// <remarks>
/// Postgres: <c>--</c> and nested <c>/* */</c> comments, <c>'…'</c> with <c>''</c> (standard_conforming_strings on,
/// the default), <c>E'…'</c> with backslash escapes, <c>$tag$…$tag$</c>, and <c>"…"</c> identifiers.
/// T-SQL: the same comments, <c>'…'</c> and <c>N'…'</c> with <c>''</c>, <c>"…"</c> and <c>[…]</c> with <c>]]</c>.
/// Something left open (a literal or comment with no end) is blanked to the end of the text.
/// </remarks>
internal static class SqlText
{
    public static string Strip(string sql, SqlDialect dialect)
    {
        ArgumentNullException.ThrowIfNull(sql);
        char[] c = sql.ToCharArray();
        int i = 0;
        while (i < c.Length)
        {
            char ch = c[i];
            if (ch == '-' && At(c, i + 1) == '-')
            {
                i = BlankLineComment(c, i);
            }
            else if (ch == '/' && At(c, i + 1) == '*')
            {
                i = BlankBlockComment(c, i);
            }
            else if (ch == '\'')
            {
                i = BlankQuoted(c, i, '\'', backslashEscapes: dialect == SqlDialect.Postgres && IsEscapeStringPrefix(c, i));
            }
            else if (ch == '"')
            {
                i = BlankQuoted(c, i, '"', backslashEscapes: false);
            }
            else if (ch == '[' && dialect == SqlDialect.TSql)
            {
                i = BlankQuoted(c, i, ']', backslashEscapes: false);
            }
            else if (ch == '$' && dialect == SqlDialect.Postgres && TryReadDollarTag(c, i, out int tagLength))
            {
                i = BlankDollarQuoted(c, i, tagLength);
            }
            else
            {
                i++;
            }
        }

        return new string(c);
    }

    /// <summary>Identifier characters: a keyword match must not run into one.</summary>
    internal static bool IsIdentifierChar(char ch) => char.IsLetterOrDigit(ch) || ch == '_' || ch == '$' || ch == '#' || ch == '@';

    private static char At(char[] c, int i) => i < c.Length ? c[i] : '\0';

    private static void Blank(char[] c, int i)
    {
        if (c[i] != '\n' && c[i] != '\r')
        {
            c[i] = ' ';
        }
    }

    private static int BlankLineComment(char[] c, int start)
    {
        int i = start;
        while (i < c.Length && c[i] != '\n')
        {
            Blank(c, i);
            i++;
        }

        return i;
    }

    /// <summary>Block comments nest, in Postgres and in T-SQL.</summary>
    private static int BlankBlockComment(char[] c, int start)
    {
        int depth = 0;
        int i = start;
        while (i < c.Length)
        {
            if (c[i] == '/' && At(c, i + 1) == '*')
            {
                depth++;
                Blank(c, i);
                Blank(c, i + 1);
                i += 2;
            }
            else if (c[i] == '*' && At(c, i + 1) == '/')
            {
                depth--;
                Blank(c, i);
                Blank(c, i + 1);
                i += 2;
                if (depth == 0)
                {
                    return i;
                }
            }
            else
            {
                Blank(c, i);
                i++;
            }
        }

        return i;
    }

    /// <summary>
    /// A quoted run from the opening character at <paramref name="start"/> to <paramref name="close"/>, where a
    /// doubled closing character stands for itself.
    /// </summary>
    private static int BlankQuoted(char[] c, int start, char close, bool backslashEscapes)
    {
        Blank(c, start);
        int i = start + 1;
        while (i < c.Length)
        {
            if (backslashEscapes && c[i] == '\\' && i + 1 < c.Length)
            {
                Blank(c, i);
                Blank(c, i + 1);
                i += 2;
            }
            else if (c[i] == close)
            {
                if (At(c, i + 1) == close)
                {
                    Blank(c, i);
                    Blank(c, i + 1);
                    i += 2;
                }
                else
                {
                    Blank(c, i);
                    return i + 1;
                }
            }
            else
            {
                Blank(c, i);
                i++;
            }
        }

        return i;
    }

    /// <summary>Postgres <c>E'…'</c>: an E standing on its own just before the quote.</summary>
    private static bool IsEscapeStringPrefix(char[] c, int quote) =>
        quote >= 1 && (c[quote - 1] == 'E' || c[quote - 1] == 'e') && (quote < 2 || !IsIdentifierChar(c[quote - 2]));

    /// <summary>
    /// Postgres dollar quoting: <c>$$</c> or <c>$tag$</c>, where the tag is an identifier without <c>$</c>. A <c>$</c>
    /// inside an identifier, or <c>$1</c>, starts nothing.
    /// </summary>
    private static bool TryReadDollarTag(char[] c, int start, out int tagLength)
    {
        tagLength = 0;
        if (start > 0 && IsIdentifierChar(c[start - 1]))
        {
            return false;
        }

        int i = start + 1;
        if (At(c, i) == '$')
        {
            tagLength = 2;
            return true;
        }

        if (i >= c.Length || !(char.IsLetter(c[i]) || c[i] == '_'))
        {
            return false;
        }

        while (i < c.Length && (char.IsLetterOrDigit(c[i]) || c[i] == '_'))
        {
            i++;
        }

        if (At(c, i) != '$')
        {
            return false;
        }

        tagLength = i - start + 1;
        return true;
    }

    private static int BlankDollarQuoted(char[] c, int start, int tagLength)
    {
        string tag = new(c, start, tagLength);
        int searchFrom = start + tagLength;
        int end = new string(c).IndexOf(tag, searchFrom, StringComparison.Ordinal);
        int stop = end < 0 ? c.Length : end + tagLength;
        for (int i = start; i < stop; i++)
        {
            Blank(c, i);
        }

        return stop;
    }
}
