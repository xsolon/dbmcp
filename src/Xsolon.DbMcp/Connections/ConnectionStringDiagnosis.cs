using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Xsolon.DbMcp.Connections;

/// <summary>A keyword a provider no longer takes, and the version that removed it, as dbmcp names them.</summary>
internal sealed record RemovedKeyword(string Keyword, string RemovedIn);

/// <summary>
/// Says why an engine's connection string doesn't parse, or sets a keyword twice, and what a failed login may owe to
/// the password, all without any of the string's text.
/// </summary>
/// <remarks>
/// <para>
/// The provider's own message can't be shown. Both parsers take everything before a pair's first <c>=</c> as its
/// keyword and quote it, lowercased, and in a pasted URI, or after a password that holds an unquoted <c>;</c>, that
/// text is the password. SqlClient also quotes a value it can't convert. Naming only "the keyword" isn't safe either:
/// after an unquoted <c>;</c> the keyword is the rest of the password, and it looks like any other word.
/// </para>
/// <para>
/// So a reason here is built from dbmcp's own sentences, keywords from the provider's list or dbmcp's list of removed
/// keywords, and part numbers. The string is split as ADO.NET's parser splits it (both providers use that parser), and
/// its pairs are applied in order to a new builder of the provider, so the part named is the one the provider stopped
/// at. A keyword is suggested only when one is a letter or two away and the part doesn't follow the password, because
/// a part after the password may be the rest of it.
/// </para>
/// <para>
/// A string that parses can still hold a split password: <c>Password=ab;Database=cd</c> is valid, and the provider
/// reads <c>cd</c> as the database. When an earlier part also sets the database, the string sets it twice, and
/// <see cref="Repeat"/> says so. When it doesn't, nothing tells the string from one that means what it says, and only
/// a failed login does: <see cref="LoginHint"/> names the keyword of the part after an unquoted password.
/// </para>
/// </remarks>
internal sealed partial class ConnectionStringDiagnosis
{
    /// <summary>The reason when nothing more precise can be said.</summary>
    internal const string NotPairs = "it isn't a list of Key=value pairs separated by ';'";

    private const string SemicolonHint = "A value that holds a ';' must be quoted, as in Password='a;b'";

    private const string AfterPasswordHint =
        "The part before it sets the password, so if the password holds a ';', quote it, as in Password='a;b'";

    private const string QuoteHint = "A quote inside a quoted value is written twice, as in Password='it''s'";

    private const string EndQuoteHint = "Quote a value that ends in a quote with the other kind, as in Password=\"ab'\"";

    private readonly string _engine;
    private readonly string _example;
    private readonly Func<DbConnectionStringBuilder> _newBuilder;
    private readonly IReadOnlyList<string> _keywords;
    private readonly IReadOnlyList<RemovedKeyword> _removed;

    /// <param name="engine">The engine as a person names it: Postgres, SQL Server.</param>
    /// <param name="example">The Key=value form, with placeholders for the values. ASCII, because the reason also goes
    /// to stderr, whose code page may have no '…'.</param>
    /// <param name="newBuilder">A new, empty builder of the engine's provider.</param>
    /// <param name="keywords">The keywords the provider takes, as it spells them, for suggestions.</param>
    /// <param name="removed">Keywords dbmcp knows the provider removed, said as removed rather than unknown.</param>
    public ConnectionStringDiagnosis(string engine, string example, Func<DbConnectionStringBuilder> newBuilder, IEnumerable<string> keywords, IReadOnlyList<RemovedKeyword> removed)
    {
        _engine = engine;
        _example = example;
        _newBuilder = newBuilder;
        _keywords = keywords.ToList();
        _removed = removed;
    }

    private enum Fault
    {
        NoEquals,
        NoKeyword,
        UnclosedQuote,
        TextAfterQuote,
        EndsInQuote,
        ControlCharacter,
    }

    private enum State
    {
        NothingYet,
        Key,
        KeyEqual,
        KeyEnd,
        UnquotedValue,
        DoubleQuoteValue,
        DoubleQuoteValueQuote,
        SingleQuoteValue,
        SingleQuoteValueQuote,
        QuotedValueEnd,
        NullTermination,
    }

    /// <summary>A scheme, then <c>://</c>, at the start: <c>postgresql://</c>, <c>sqlserver://</c>,
    /// <c>jdbc:postgresql://</c>.</summary>
    [GeneratedRegex(@"\A\s*[A-Za-z][A-Za-z0-9+.\-]*(?::[A-Za-z][A-Za-z0-9+.\-]*)*://", RegexOptions.CultureInvariant)]
    private static partial Regex UriForm();

    /// <summary>
    /// Why <paramref name="configured"/> doesn't parse, for a string the provider refused. The text holds nothing
    /// taken from the string: no keyword it spells, no value, no fragment.
    /// </summary>
    public string Explain(string configured)
    {
        if (UriForm().IsMatch(configured))
        {
            return $"it looks like a URI (scheme://...), and dbmcp takes Key=value pairs separated by ';', such as " +
                   $"{_example} for {_engine}";
        }

        var pairs = new List<Pair>();
        if (Split(configured, pairs) is (Fault fault, int faultPart))
        {
            bool afterPassword = pairs.Count > 0 && IsPassword(pairs[^1].Keyword);
            return SayFault(fault, faultPart, afterPassword);
        }

        DbConnectionStringBuilder builder = _newBuilder();
        for (int i = 0; i < pairs.Count; i++)
        {
            Pair pair = pairs[i];
            if (Applies(builder, pair))
            {
                continue;
            }

            bool afterPassword = i > 0 && IsPassword(pairs[i - 1].Keyword);
            string part = Number(pair.Part);
            if (pair.Keyword.Contains(';', StringComparison.Ordinal))
            {
                // ADO.NET reads on to the next '=', so "Password=ab;cd;x=1" has the keyword "cd;x". A person sees
                // a part with no '='.
                return SayFault(Fault.NoEquals, pair.Part, afterPassword);
            }

            if (Removed(pair.Keyword) is RemovedKeyword removed)
            {
                return $"part {part} names {removed.Keyword}, which {removed.RemovedIn} removed. Take it out of the string";
            }

            if (!Takes(builder, pair.Keyword))
            {
                string unknown = $"part {part} names a keyword that {_engine} doesn't take";
                if (afterPassword)
                {
                    return $"{unknown}. {AfterPasswordHint}";
                }

                return Suggest(pair.Keyword) is string suggestion
                    ? $"{unknown}. Did you mean '{suggestion}'?"
                    : $"{unknown}. {SemicolonHint}";
            }

            string value = $"part {part} has a value that its keyword doesn't take";
            return afterPassword ? $"{value}. {AfterPasswordHint}" : value;
        }

        // Every pair applies one at a time, yet the provider refused the whole. Say what it takes.
        return $"{NotPairs} that it takes, such as {_example} for {_engine}";
    }

    /// <summary>
    /// Why a string the provider parsed still can't be served: it sets a keyword twice, and the provider keeps the
    /// later value without a word. After a password that holds an unquoted <c>;</c>, that value is the rest of the
    /// password. Null when no keyword is set twice. Synonyms count as one keyword (Database and Initial Catalog on SQL
    /// Server), and the keyword is named as the provider names it.
    /// </summary>
    public string? Repeat(string configured)
    {
        var pairs = new List<Pair>();
        if (Split(configured, pairs) is not null)
        {
            return null;
        }

        var setIn = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < pairs.Count; i++)
        {
            if (Canonical(pairs[i]) is not string keyword)
            {
                continue;
            }

            if (setIn.TryGetValue(keyword, out int earlier))
            {
                string reason = $"part {Number(pairs[i].Part)} of its connection string sets {keyword}, which part {Number(earlier)} already set";
                return i > 0 && IsPassword(pairs[i - 1].Keyword) && !pairs[i - 1].Quoted ? $"{reason}. {AfterPasswordHint}" : reason;
            }

            setIn[keyword] = pairs[i].Part;
        }

        return null;
    }

    /// <summary>
    /// What to add to a login that failed on its password, when the string's password is unquoted and another part
    /// follows it: that part may be the rest of the password. Null otherwise. The part is named by the keyword it sets,
    /// as the provider names it.
    /// </summary>
    public string? LoginHint(string configured)
    {
        var pairs = new List<Pair>();
        if (Split(configured, pairs) is not null)
        {
            return null;
        }

        int password = pairs.FindLastIndex(p => Canonical(p) == "Password");
        if (password < 0 || password == pairs.Count - 1 || pairs[password].Quoted)
        {
            return null;
        }

        return Canonical(pairs[password + 1]) is string keyword
            ? $"The part after the password sets {keyword}. If the password holds a ';', quote it, as in Password='a;b'."
            : null;
    }

    /// <summary>
    /// Why the provider refuses a string that parses when it creates a connection, from settings that don't go
    /// together: SqlClient refuses <c>Authentication=ActiveDirectoryIntegrated</c> with a password, and Npgsql
    /// <c>Target Session Attributes</c> other than any with one host. Null when <paramref name="create"/> makes a
    /// connection, which is disposed unopened.
    /// </summary>
    /// <remarks>
    /// The provider's message names the settings that don't go together, so it is shown, but only when it holds none
    /// of the string's values of three characters or more, compared without case; otherwise the reason names the
    /// exception's type. A shorter value can't carry enough of a secret to matter, and checking it would hide nearly
    /// every message.
    /// </remarks>
    public string? Refusal(string configured, Func<DbConnection> create)
    {
        try
        {
            create().Dispose();
            return null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return Refused(configured, ex);
        }
    }

    private string Refused(string configured, Exception refusal)
    {
        string message = refusal.Message.ReplaceLineEndings(" ").Trim().TrimEnd('.');
        var pairs = new List<Pair>();
        bool quotesNothing = message.Length > 0 && Split(configured, pairs) is null && !pairs.Any(p =>
            p.Value?.Trim() is { Length: >= 3 } value && message.Contains(value, StringComparison.OrdinalIgnoreCase));
        return quotesNothing
            ? $"the {_engine} provider refuses its connection string: {message}"
            : $"the {_engine} provider refuses its connection string ({refusal.GetType().Name}), as it does when two of " +
              "its settings don't go together. dbmcp doesn't show the provider's message, which quotes part of the string";
    }

    /// <summary>
    /// The keyword a pair sets, as the provider's own list spells it. The pair is applied to a new builder, which
    /// writes its keyword under the one name the provider maps every synonym to (UID and User ID to User ID, Database
    /// to Initial Catalog). Null for a pair with no value, which sets nothing, and for a name the list doesn't hold, so
    /// nothing taken from the string is ever returned.
    /// </summary>
    private string? Canonical(Pair pair)
    {
        if (pair.Value is null)
        {
            return null;
        }

        DbConnectionStringBuilder builder = _newBuilder();
        if (!Applies(builder, pair))
        {
            return null;
        }

        string written;
        try
        {
            written = builder.ConnectionString;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }

        int equals = written.IndexOf('=', StringComparison.Ordinal);
        if (equals <= 0)
        {
            return null;
        }

        string name = written[..equals].Trim();
        return _keywords.FirstOrDefault(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase));
    }

    private static string SayFault(Fault fault, int part, bool afterPassword)
    {
        string where = $"part {Number(part)}";
        string semicolon = afterPassword ? AfterPasswordHint : SemicolonHint;
        return fault switch
        {
            Fault.NoEquals => $"{where} has no '='. {semicolon}",
            Fault.NoKeyword => $"{where} has no keyword before its '='. {semicolon}",
            Fault.UnclosedQuote => $"{where} opens a quote that doesn't close. {QuoteHint}",
            Fault.TextAfterQuote => $"{where} has more text after its closing quote. {QuoteHint}",
            Fault.EndsInQuote => $"{where} has a value that ends in a quote but doesn't start with one. {EndQuoteHint}",
            _ => $"{where} holds a control character",
        };
    }

    private static string Number(int part) => part.ToString(CultureInfo.InvariantCulture);

    /// <summary>Applies one pair as the provider's parser does: a pair with no value removes its keyword.</summary>
    private static bool Applies(DbConnectionStringBuilder builder, Pair pair)
    {
        try
        {
            if (pair.Value is null)
            {
                builder.Remove(pair.Keyword);
            }
            else
            {
                builder[pair.Keyword] = pair.Value;
            }

            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }

    private static bool Takes(DbConnectionStringBuilder builder, string keyword)
    {
        try
        {
            return builder.ContainsKey(keyword);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }

    private RemovedKeyword? Removed(string keyword)
    {
        string wanted = Normalize(keyword);
        return _removed.FirstOrDefault(r => Normalize(r.Keyword) == wanted);
    }

    /// <summary>The one keyword the provider takes that is closest to <paramref name="keyword"/>, within one edit for
    /// a keyword of up to four letters and two for a longer one; none when two are equally close.</summary>
    private string? Suggest(string keyword)
    {
        string wanted = Normalize(keyword);
        if (wanted.Length == 0)
        {
            return null;
        }

        string? best = null;
        int bestDistance = int.MaxValue;
        bool tie = false;
        foreach (string candidate in _keywords)
        {
            string known = Normalize(candidate);
            int allowed = known.Length <= 4 ? 1 : 2;
            if (Math.Abs(known.Length - wanted.Length) > allowed)
            {
                continue;
            }

            int distance = Distance(wanted, known);
            if (distance > allowed)
            {
                continue;
            }

            if (distance < bestDistance)
            {
                best = candidate;
                bestDistance = distance;
                tie = false;
            }
            else if (distance == bestDistance)
            {
                tie = true;
            }
        }

        return tie ? null : best;
    }

    /// <summary>Edits from one to the other: a letter added, dropped or changed, or two neighbours swapped.</summary>
    private static int Distance(string a, string b)
    {
        int[,] d = new int[a.Length + 1, b.Length + 1];
        for (int i = 0; i <= a.Length; i++)
        {
            d[i, 0] = i;
        }

        for (int j = 0; j <= b.Length; j++)
        {
            d[0, j] = j;
        }

        for (int i = 1; i <= a.Length; i++)
        {
            for (int j = 1; j <= b.Length; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + cost);
                if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1])
                {
                    d[i, j] = Math.Min(d[i, j], d[i - 2, j - 2] + 1);
                }
            }
        }

        return d[a.Length, b.Length];
    }

    /// <summary>Lowercase, without spaces: "User ID" and "userid" are the same keyword for a suggestion.</summary>
    private static string Normalize(string keyword) =>
        new string(keyword.Where(c => !char.IsWhiteSpace(c)).ToArray()).ToLowerInvariant();

    private static bool IsPassword(string keyword)
    {
        string name = Normalize(keyword);
        return name is "password" or "pwd" or "psw" || name.EndsWith("password", StringComparison.Ordinal);
    }

    /// <summary>
    /// Splits the string into pairs as ADO.NET's parser does (DbConnectionOptions, without ODBC rules), and notes the
    /// part each starts in: one more than the ';' before it outside a quoted value. Returns the first fault in the
    /// string's form and its part, or null when every pair has the form.
    /// </summary>
    private static (Fault Fault, int Part)? Split(string text, List<Pair> pairs)
    {
        var buffer = new StringBuilder();
        int position = 0;
        int semicolons = 0;
        while (position < text.Length)
        {
            if (NextPair(text, ref position, ref semicolons, buffer, out Pair? pair) is { } fault)
            {
                return fault;
            }

            if (pair is not null)
            {
                pairs.Add(pair);
            }
        }

        return null;
    }

    /// <summary>One pair, state by state as DbConnectionOptions.GetKeyValuePair reads it.</summary>
    private static (Fault Fault, int Part)? NextPair(string text, ref int position, ref int semicolons, StringBuilder buffer, out Pair? pair)
    {
        buffer.Clear();
        pair = null;
        string? keyword = null;
        string? value = null;
        bool quoted = false;
        int part = semicolons + 1;
        State state = State.NothingYet;
        char c = '\0';
        for (; position < text.Length; position++)
        {
            c = text[position];
            switch (state)
            {
                case State.NothingYet:
                    if (c == ';')
                    {
                        semicolons++;
                        continue;
                    }

                    if (char.IsWhiteSpace(c))
                    {
                        continue;
                    }

                    if (c == '\0')
                    {
                        state = State.NullTermination;
                        continue;
                    }

                    if (char.IsControl(c))
                    {
                        return (Fault.ControlCharacter, semicolons + 1);
                    }

                    part = semicolons + 1;
                    if (c == '=')
                    {
                        state = State.KeyEqual;
                        continue;
                    }

                    state = State.Key;
                    break;

                case State.Key:
                    if (c == '=')
                    {
                        state = State.KeyEqual;
                        continue;
                    }

                    if (c == ';')
                    {
                        semicolons++;
                    }
                    else if (!char.IsWhiteSpace(c) && char.IsControl(c))
                    {
                        return (Fault.ControlCharacter, part);
                    }

                    break;

                case State.KeyEqual:
                    if (c == '=')
                    {
                        // "==" is an '=' inside the keyword.
                        state = State.Key;
                        break;
                    }

                    keyword = KeyName(buffer);
                    if (keyword.Length == 0)
                    {
                        return (Fault.NoKeyword, part);
                    }

                    buffer.Clear();
                    state = State.KeyEnd;
                    goto case State.KeyEnd;

                case State.KeyEnd:
                    if (char.IsWhiteSpace(c))
                    {
                        continue;
                    }

                    if (c == '\'')
                    {
                        state = State.SingleQuoteValue;
                        quoted = true;
                        continue;
                    }

                    if (c == '"')
                    {
                        state = State.DoubleQuoteValue;
                        quoted = true;
                        continue;
                    }

                    if (c is ';' or '\0')
                    {
                        goto Exit;
                    }

                    if (char.IsControl(c))
                    {
                        return (Fault.ControlCharacter, part);
                    }

                    state = State.UnquotedValue;
                    break;

                case State.UnquotedValue:
                    if (char.IsWhiteSpace(c))
                    {
                        break;
                    }

                    if (char.IsControl(c) || c == ';')
                    {
                        goto Exit;
                    }

                    break;

                case State.DoubleQuoteValue:
                    if (c == '"')
                    {
                        state = State.DoubleQuoteValueQuote;
                        continue;
                    }

                    if (c == '\0')
                    {
                        return (Fault.ControlCharacter, part);
                    }

                    break;

                case State.DoubleQuoteValueQuote:
                    if (c == '"')
                    {
                        state = State.DoubleQuoteValue;
                        break;
                    }

                    value = buffer.ToString();
                    state = State.QuotedValueEnd;
                    goto case State.QuotedValueEnd;

                case State.SingleQuoteValue:
                    if (c == '\'')
                    {
                        state = State.SingleQuoteValueQuote;
                        continue;
                    }

                    if (c == '\0')
                    {
                        return (Fault.ControlCharacter, part);
                    }

                    break;

                case State.SingleQuoteValueQuote:
                    if (c == '\'')
                    {
                        state = State.SingleQuoteValue;
                        break;
                    }

                    value = buffer.ToString();
                    state = State.QuotedValueEnd;
                    goto case State.QuotedValueEnd;

                case State.QuotedValueEnd:
                    if (char.IsWhiteSpace(c))
                    {
                        continue;
                    }

                    if (c == ';')
                    {
                        goto Exit;
                    }

                    if (c == '\0')
                    {
                        state = State.NullTermination;
                        continue;
                    }

                    return (Fault.TextAfterQuote, part);

                case State.NullTermination:
                    if (c == '\0' || char.IsWhiteSpace(c))
                    {
                        continue;
                    }

                    return (Fault.ControlCharacter, semicolons + 1);
            }

            buffer.Append(c);
        }

    Exit:
        switch (state)
        {
            case State.Key:
                return (Fault.NoEquals, part);
            case State.SingleQuoteValue:
            case State.DoubleQuoteValue:
                return (Fault.UnclosedQuote, part);
            case State.KeyEqual:
                keyword = KeyName(buffer);
                if (keyword.Length == 0)
                {
                    return (Fault.NoKeyword, part);
                }

                break;
            case State.UnquotedValue:
                value = buffer.ToString().TrimEnd();
                if (value[^1] is '\'' or '"')
                {
                    return (Fault.EndsInQuote, part);
                }

                break;
            case State.SingleQuoteValueQuote:
            case State.DoubleQuoteValueQuote:
                value = buffer.ToString();
                break;
        }

        if (c == ';' && position < text.Length)
        {
            semicolons++;
            position++;
        }

        if (keyword is not null)
        {
            pair = new Pair(part, keyword, value, quoted);
        }

        return null;
    }

    /// <summary>The keyword as ADO.NET passes it on: without trailing white space, lowercased.</summary>
    private static string KeyName(StringBuilder buffer) => buffer.ToString().TrimEnd().ToLowerInvariant();

    /// <param name="Part">The part it starts in, counting from 1.</param>
    /// <param name="Value">Null for a pair with nothing after its '=', which the parser removes.</param>
    /// <param name="Quoted">The value is in quotes, so a ';' in it can't have split it.</param>
    private sealed record Pair(int Part, string Keyword, string? Value, bool Quoted);
}
