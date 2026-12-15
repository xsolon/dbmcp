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
/// Each dialect follows its engine's own lexer, so a token ends where the engine ends it. Text that reads as one
/// statement here and as two on the server is how a read-only connection gets past the read check.
/// <para>Postgres (scan.l): <c>--</c> comments end at CR or LF; <c>/* */</c> comments nest; <c>'…'</c> with <c>''</c>
/// (standard_conforming_strings on, the default), which also covers <c>N'…'</c>, <c>B'…'</c>, <c>X'…'</c> and
/// <c>U&amp;'…'</c>; <c>E'…'</c> with backslash escapes, kept across a continuation (a second <c>'…'</c> after white
/// space that holds a line break); <c>$tag$…$tag$</c>; and <c>"…"</c> identifiers. Identifier characters are letters,
/// digits, <c>_</c>, <c>$</c> and every character past ASCII, so <c>a$$</c> is one name, while <c>@</c> and <c>#</c>
/// are operator characters and a quote may start right after them.</para>
/// <para>T-SQL: <c>--</c> comments end at CR or LF; <c>/* */</c> comments nest; <c>'…'</c> and <c>N'…'</c> with
/// <c>''</c>; <c>"…"</c> with <c>""</c>; <c>[…]</c> with <c>]]</c>. Identifier characters are letters, digits,
/// <c>_</c>, <c>@</c>, <c>#</c> and <c>$</c>.</para>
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
                i = BlankQuoted(c, i, '\'', backslashEscapes: false);
            }
            else if (ch == '"')
            {
                i = BlankQuoted(c, i, '"', backslashEscapes: false);
            }
            else if (ch == '[' && dialect == SqlDialect.TSql)
            {
                i = BlankQuoted(c, i, ']', backslashEscapes: false);
            }
            else if (dialect == SqlDialect.Postgres && (ch is 'E' or 'e') && At(c, i + 1) == '\'')
            {
                // A word that starts with E': an escape string, whose E stays as code. (Inside a word the E would
                // have been skipped with it.)
                i = BlankEscapeString(c, i + 1);
            }
            else if (ch == '$' && dialect == SqlDialect.Postgres && TryReadDollarTag(c, i, out int tagLength))
            {
                i = BlankDollarQuoted(c, i, tagLength);
            }
            else if (dialect == SqlDialect.Postgres && IsIdentifierChar(ch, dialect))
            {
                // A whole word, keyword, name or number, so a $ or E' inside it starts nothing.
                i = SkipWord(c, i);
            }
            else
            {
                i++;
            }
        }

        return new string(c);
    }

    /// <summary>Identifier characters in the dialect: a keyword match must not run into one.</summary>
    /// <remarks>Postgres: ASCII letters and digits, <c>_</c>, <c>$</c>, and every character past ASCII (scan.l's
    /// <c>\200-\377</c>, which every server encoding uses only for such characters). T-SQL: letters and digits,
    /// <c>_</c>, <c>@</c>, <c>#</c> and <c>$</c>.</remarks>
    internal static bool IsIdentifierChar(char ch, SqlDialect dialect) => dialect == SqlDialect.Postgres
        ? char.IsAsciiLetterOrDigit(ch) || ch == '_' || ch == '$' || ch > '\x7f'
        : char.IsLetterOrDigit(ch) || ch == '_' || ch == '$' || ch == '#' || ch == '@';

    private static char At(char[] c, int i) => i < c.Length ? c[i] : '\0';

    private static void Blank(char[] c, int i)
    {
        if (c[i] != '\n' && c[i] != '\r')
        {
            c[i] = ' ';
        }
    }

    private static bool IsLineBreak(char ch) => ch is '\n' or '\r';

    /// <summary>A <c>--</c> comment, to the next CR or LF: both engines end it at either.</summary>
    private static int BlankLineComment(char[] c, int start)
    {
        int i = start;
        while (i < c.Length && !IsLineBreak(c[i]))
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
    private static int BlankQuoted(char[] c, int start, char close, bool backslashEscapes) =>
        BlankQuoted(c, start, close, backslashEscapes, out _);

    private static int BlankQuoted(char[] c, int start, char close, bool backslashEscapes, out bool closed)
    {
        closed = false;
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
                    closed = true;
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

    /// <summary>
    /// Postgres <c>E'…'</c> from its quote, with every continuation: a <c>'…'</c> that follows after white space
    /// holding a line break is the same constant, and keeps the backslash escapes (scan.l's xqs state goes back to the
    /// state it left). A plain string's continuation needs no such care, because it reads as a new plain string.
    /// </summary>
    private static int BlankEscapeString(char[] c, int quote)
    {
        int end = BlankQuoted(c, quote, '\'', backslashEscapes: true, out bool closed);
        while (closed && Continuation(c, end) is int next)
        {
            // Between the segments lie only white space and comments, blanked as comments are.
            for (int i = end; i < next; i++)
            {
                Blank(c, i);
            }

            end = BlankQuoted(c, next, '\'', backslashEscapes: true, out closed);
        }

        return end;
    }

    /// <summary>
    /// Where a string constant continues after its closing quote, or null: scan.l's <c>{quotecontinue}</c>, which is
    /// horizontal white space and <c>--</c> comments, a CR or LF, then white space and <c>--</c> comments each ended
    /// by a line break, then a quote. Postgres white space is space, tab, CR, LF, FF and VT, nothing more.
    /// </summary>
    private static int? Continuation(char[] c, int start)
    {
        int i = start;
        while (true)
        {
            if (i < c.Length && c[i] is ' ' or '\t' or '\f' or '\v')
            {
                i++;
            }
            else if (At(c, i) == '-' && At(c, i + 1) == '-')
            {
                i = SkipLineComment(c, i);
            }
            else
            {
                break;
            }
        }

        if (i >= c.Length || !IsLineBreak(c[i]))
        {
            return null;
        }

        i++;
        while (i < c.Length)
        {
            if (c[i] is ' ' or '\t' or '\f' or '\v' or '\n' or '\r')
            {
                i++;
            }
            else if (c[i] == '-' && At(c, i + 1) == '-')
            {
                int end = SkipLineComment(c, i);
                if (end >= c.Length)
                {
                    return null;
                }

                i = end + 1;
            }
            else
            {
                break;
            }
        }

        return At(c, i) == '\'' ? i : null;
    }

    private static int SkipLineComment(char[] c, int start)
    {
        int i = start;
        while (i < c.Length && !IsLineBreak(c[i]))
        {
            i++;
        }

        return i;
    }

    /// <summary>A Postgres word: a keyword, a name, or a number with what runs on from it.</summary>
    private static int SkipWord(char[] c, int start)
    {
        int i = start;
        while (i < c.Length && IsIdentifierChar(c[i], SqlDialect.Postgres))
        {
            i++;
        }

        return i;
    }

    /// <summary>
    /// Postgres dollar quoting: <c>$$</c> or <c>$tag$</c>, where the tag starts with an ASCII letter, <c>_</c> or a
    /// character past ASCII, and goes on with those and digits (scan.l's <c>dolq_start</c> and <c>dolq_cont</c>).
    /// The caller has already skipped any word this <c>$</c> belongs to, and <c>$1</c> starts nothing.
    /// </summary>
    private static bool TryReadDollarTag(char[] c, int start, out int tagLength)
    {
        tagLength = 0;
        int i = start + 1;
        if (At(c, i) == '$')
        {
            tagLength = 2;
            return true;
        }

        if (i >= c.Length || !IsDollarTagStart(c[i]))
        {
            return false;
        }

        while (i < c.Length && (IsDollarTagStart(c[i]) || char.IsAsciiDigit(c[i])))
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

    private static bool IsDollarTagStart(char ch) => char.IsAsciiLetter(ch) || ch == '_' || ch > '\x7f';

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
