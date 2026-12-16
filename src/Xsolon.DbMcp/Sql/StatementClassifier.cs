using System;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text.RegularExpressions;

namespace Xsolon.DbMcp.Sql;

/// <summary>What the read check found in a text.</summary>
/// <param name="IsRead">The text is a read: on Postgres one statement the rules call a read, on SQL Server a batch
/// the T-SQL rules call a read.</param>
/// <param name="Reason">Why it is not a read ("starts with UPDATE"), or null when it is one.</param>
/// <param name="IsEmpty">Nothing but white space and comments.</param>
/// <param name="IsSingleStatement">Nothing but white space follows the first top-level <c>;</c>.</param>
/// <param name="StatementEnd">Where the first statement ends in the original text (its <c>;</c>, or the end).</param>
internal sealed record Classification(bool IsRead, string? Reason, bool IsEmpty, bool IsSingleStatement, int StatementEnd);

/// <summary>
/// The read check: is this text a read? It is a list of what counts as a read, not a list of write keywords, so
/// whatever it doesn't recognise counts as "may write". <c>ReadOnly</c> connections and <c>explain_query</c> ask it.
/// It reads the text, not what the server will do, and is no security boundary: the logins are.
/// </summary>
internal static partial class StatementClassifier
{
    private static readonly string[] PostgresReadStarts = ["SELECT", "WITH", "VALUES", "TABLE", "SHOW"];

    /// <summary>The ways a Postgres statement that starts as a read can write or lock: a data-modifying WITH,
    /// SELECT … INTO, and SELECT … FOR UPDATE / FOR NO KEY UPDATE (UPDATE covers both).</summary>
    /// <remarks>Word boundaries are Postgres identifier characters (letters, digits, <c>_</c>, <c>$</c>), so
    /// <c>update_date</c> is not UPDATE.</remarks>
    [GeneratedRegex(@"(?<![\w$])(INSERT|UPDATE|DELETE|MERGE|INTO)(?![\w$])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PostgresWriteWords();

    /// <summary>SELECT … FOR SHARE / FOR KEY SHARE: row locks.</summary>
    [GeneratedRegex(@"(?<![\w$])FOR\s+(KEY\s+)?SHARE(?![\w$])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PostgresForShare();

    /// <summary>The first keywords a T-SQL read batch may start with. A procedure called without EXEC (allowed as a
    /// batch's first statement) starts with its own name, so it is not one.</summary>
    private static readonly string[] TSqlReadStarts = ["SELECT", "WITH", "DECLARE", "SET", "IF", "USE", "PRINT", "BEGIN", "WHILE"];

    /// <summary>The single words that can write, run code, end a transaction or reach another server. All reserved in
    /// T-SQL, so an unbracketed identifier can't be one.</summary>
    /// <remarks>Word boundaries are T-SQL identifier characters (letters, digits, <c>_</c>, <c>@</c>, <c>#</c>,
    /// <c>$</c>), so <c>update_date</c> and <c>@delete</c> are not words here.</remarks>
    [GeneratedRegex(
        @"(?<![\w@#$])(INSERT|UPDATE|DELETE|MERGE|TRUNCATE|CREATE|ALTER|DROP|GRANT|REVOKE|DENY|EXEC|EXECUTE|BULK|DBCC|BACKUP|RESTORE|KILL|RECONFIGURE|SHUTDOWN|CHECKPOINT|SETUSER|INTO|OPENROWSET|OPENQUERY|OPENDATASOURCE|WRITETEXT|UPDATETEXT|COMMIT|ROLLBACK)(?![\w@#$])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TSqlWriteWords();

    /// <summary>The phrases that start a transaction or switch a trigger: BEGIN TRAN (and its TRANSACTION and
    /// DISTRIBUTED forms), SAVE TRAN, ENABLE and DISABLE TRIGGER.</summary>
    [GeneratedRegex(
        @"(?<![\w@#$])(BEGIN\s+(DISTRIBUTED\s+)?TRAN(SACTION)?|SAVE\s+TRAN(SACTION)?|(ENABLE|DISABLE)\s+TRIGGER)(?![\w@#$])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TSqlWritePhrases();

    /// <summary>The words that end or start a transaction: what explain_query with analyze can't take.</summary>
    [GeneratedRegex(
        @"(?<![\w@#$])(COMMIT|ROLLBACK|BEGIN\s+(DISTRIBUTED\s+)?TRAN(SACTION)?|SAVE\s+TRAN(SACTION)?)(?![\w@#$])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TSqlTransactionControl();

    /// <summary>The statements explain_query with analyze runs on SQL Server: the ones SET STATISTICS PROFILE plans,
    /// with a WITH before them.</summary>
    private static readonly string[] TSqlAnalyzeStarts = ["SELECT", "WITH", "INSERT", "UPDATE", "DELETE", "MERGE"];

    /// <summary>What runs SQL the check can't read: EXEC in every form (a procedure, a string, sp_executesql,
    /// INSERT … EXEC, EXEC … AT), and the pass-through rowset functions, whose text runs in another session. A COMMIT
    /// in that SQL ends explain_query's rolled-back transaction, and what runs after it stays.</summary>
    [GeneratedRegex(
        @"(?<![\w@#$])(EXEC|EXECUTE|OPENQUERY|OPENROWSET|OPENDATASOURCE)(?![\w@#$])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TSqlHiddenCode();

    /// <summary>SET PARSEONLY in any form: refused on every connection.</summary>
    [GeneratedRegex(@"(?<![\w@#$])PARSEONLY(?![\w@#$])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TSqlParseOnly();

    /// <summary>A common table expression's definition, <c>WITH name [(columns)] AS (</c> or <c>, name … AS (</c>, with
    /// its name. A name in brackets or double quotes is blank in stripped text, so the name comes back empty.</summary>
    [GeneratedRegex(
        @"(?:(?<![\w@#$])WITH|,)\s*(?<name>[\w@#$]*)\s*(?:\([^()]*\)\s*)?(?<![\w@#$])AS\s*\(",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TSqlCommonTableExpression();

    public static Classification Classify(string text, SqlDialect dialect)
    {
        ArgumentNullException.ThrowIfNull(text);
        string stripped = SqlText.Strip(text, dialect);
        if (string.IsNullOrWhiteSpace(stripped))
        {
            return new Classification(false, "is empty", IsEmpty: true, IsSingleStatement: false, StatementEnd: 0);
        }

        int end = stripped.Length;
        bool single = true;
        int semicolon = stripped.IndexOf(';');
        if (semicolon >= 0)
        {
            end = semicolon;
            single = string.IsNullOrWhiteSpace(stripped[(semicolon + 1)..]);
        }

        if (dialect == SqlDialect.TSql)
        {
            // A T-SQL read is a batch: DECLARE, SET and SELECT together are one read. Statement boundaries still
            // matter to explain_query, which takes one statement.
            string? batchReason = TSqlReason(stripped);
            return new Classification(batchReason is null, batchReason, false, single, end);
        }

        if (!single)
        {
            return new Classification(false, "holds more than one statement", false, false, end);
        }

        string? reason = PostgresReason(stripped[..end]);
        return new Classification(reason is null, reason, false, true, end);
    }

    /// <summary>
    /// What no connection runs, whatever its policy, or null. T-SQL: <c>SET PARSEONLY</c>, because inside one batch a
    /// later <c>SET PARSEONLY OFF</c> applies when the batch is parsed, so the statements between them run (a
    /// "parse-only" check has created a table this way, and left a transaction holding locks).
    /// </summary>
    /// <remarks>
    /// With <paramref name="forExplainAnalyze"/>, explain_query runs the statement inside a transaction that is rolled
    /// back, so on T-SQL it must be a SELECT, INSERT, UPDATE, DELETE or MERGE (a WITH may lead) that holds no word that
    /// ends or starts a transaction, and nothing that runs SQL the check can't read: EXEC, or a pass-through rowset
    /// function. A COMMIT inside dynamic SQL or a procedure ends that transaction early, and what runs after it stays
    /// (Msg 266 follows, but the write is kept).
    /// </remarks>
    public static string? Refusal(string text, SqlDialect dialect, bool forExplainAnalyze)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (dialect != SqlDialect.TSql)
        {
            return null;
        }

        string stripped = SqlText.Strip(text, dialect);
        if (TSqlParseOnly().IsMatch(stripped))
        {
            return "SET PARSEONLY is refused on every connection: inside one batch a later SET PARSEONLY OFF applies " +
                   "when the batch is parsed, so the statements between them run. Nothing was sent. explain_query shows " +
                   "a plan without running anything";
        }

        return forExplainAnalyze ? TSqlAnalyzeRefusal(stripped) : null;
    }

    private const string AnalyzeRuns = "explain_query with analyze runs the statement inside a transaction that is rolled back";

    private const string AnalyzeAlternative = "Nothing was sent. Without analyze, explain_query shows the plan and runs nothing";

    /// <summary>Why explain_query with analyze can't run this T-SQL statement, or null.</summary>
    private static string? TSqlAnalyzeRefusal(string statement)
    {
        Match control = TSqlTransactionControl().Match(statement);
        if (control.Success)
        {
            return $"{AnalyzeRuns}, and this text holds {Normalize(control.Value)}, which would end it early. Nothing was sent";
        }

        string first = FirstWord(statement, skip: ";(");
        if (!TSqlAnalyzeStarts.Contains(first, StringComparer.OrdinalIgnoreCase))
        {
            return $"{AnalyzeRuns}, and on SQL Server it takes a SELECT, INSERT, UPDATE, DELETE or MERGE, with or without " +
                   $"WITH. This one {StartReason(statement, first)}. {AnalyzeAlternative}";
        }

        Match hidden = TSqlHiddenCode().Match(statement);
        if (hidden.Success)
        {
            return $"{AnalyzeRuns}, and this statement holds {hidden.Value.ToUpperInvariant()}, which runs SQL that can end " +
                   $"that transaction early or run outside it. {AnalyzeAlternative}";
        }

        return null;
    }

    /// <summary>What counts as a read, in a sentence, for a refusal.</summary>
    public static string ReadRule(SqlDialect dialect) => dialect switch
    {
        SqlDialect.Postgres =>
            "On a read-only connection only one read statement runs: one statement that starts with SELECT, WITH, VALUES, " +
            "TABLE or SHOW and holds no INSERT, UPDATE, DELETE, MERGE, INTO or FOR SHARE.",
        _ =>
            "On a read-only connection only a read runs: a batch that starts with SELECT, WITH, DECLARE, SET, IF, USE, " +
            "PRINT, BEGIN or WHILE and holds no INSERT, UPDATE, DELETE, MERGE, INTO, EXEC, CREATE, ALTER, DROP, " +
            "TRUNCATE, COMMIT, ROLLBACK, BEGIN TRAN or other write; a #temp table or @table variable may be written.",
    };

    /// <summary>
    /// Null when the T-SQL batch is a read; otherwise why it isn't. A write word whose target is a #temp table or a
    /// @table variable doesn't count: they belong to the session, and the session ends with the call.
    /// </summary>
    private static string? TSqlReason(string batch)
    {
        string first = FirstWord(batch, skip: ";(");
        if (!TSqlReadStarts.Contains(first, StringComparer.OrdinalIgnoreCase))
        {
            return StartReason(batch, first);
        }

        Match phrase = TSqlWritePhrases().Match(batch);
        if (phrase.Success)
        {
            return $"holds {Normalize(phrase.Value)}";
        }

        MatchCollection writes = TSqlWriteWords().Matches(batch);
        if (writes.Count == 0)
        {
            return null;
        }

        // A #name can name a common table expression (WITH #c AS (SELECT … FROM dbo.t) DELETE FROM #c writes dbo.t),
        // and the server compares that name by the collation, so #C and a full-width #ｃ match too. A batch that
        // defines one whose name starts with # or is quoted gets no exemption at all.
        bool cteMayBeSessionName = TSqlCommonTableExpression().Matches(batch).Any(m => !IsPlainName(m.Groups["name"].Value));
        foreach (Match write in writes)
        {
            string word = write.Value.ToUpperInvariant();
            if (!TargetsSessionTable(batch, write, out string? target, out int afterTarget))
            {
                return $"holds {word}";
            }

            if (cteMayBeSessionName && word is "INSERT" or "UPDATE" or "DELETE" or "MERGE" or "INTO")
            {
                return $"holds {word} {target}, which may name one of the batch's common table expressions";
            }

            if (target[0] == '#' && word is "UPDATE" or "DELETE" && HasFromClause(batch, afterTarget))
            {
                return $"holds {word} {target} with a FROM clause, where {target} may be an alias of another table. " +
                       "A FROM after the statement's ; doesn't count";
            }
        }

        return null;
    }

    /// <summary>"starts with UPDATE", or "starts with app.rename_item (a procedure call)": a batch's first statement
    /// may call a procedure without EXEC (sp_rename …, app.rename_item …).</summary>
    private static string StartReason(string batch, string first)
    {
        string name = FirstName(batch, skip: ";(");
        return first.Length > 0 && (!IsKeywordLike(first) || name.Contains('.', StringComparison.Ordinal))
            ? $"starts with {name} (a procedure call)"
            : $"starts with {Describe(first)}";
    }

    /// <summary>
    /// Whether a write word acts on a #temp table or @table variable only: <c>SELECT … INTO #t</c>, <c>INSERT [INTO] #t</c>,
    /// <c>UPDATE #t</c>, <c>DELETE [FROM] #t</c>, <c>MERGE [INTO] #t</c>, <c>TRUNCATE TABLE #t</c>, <c>CREATE TABLE #t</c>,
    /// <c>DROP TABLE [IF EXISTS] #t</c> (one table), which, and where the text goes on after it. Anything it can't read
    /// that way counts as a write.
    /// </summary>
    private static bool TargetsSessionTable(string batch, Match write, [NotNullWhen(true)] out string? target, out int afterTarget)
    {
        int i = write.Index + write.Length;
        target = SessionTarget(batch, write, ref i);
        afterTarget = i;
        return target is not null && IsSessionTable(target);
    }

    private static string? SessionTarget(string batch, Match write, ref int i)
    {
        string next = NextToken(batch, ref i);
        return write.Value.ToUpperInvariant() switch
        {
            "INTO" or "UPDATE" => next,
            "INSERT" or "MERGE" => Is(next, "INTO") ? NextToken(batch, ref i) : next,
            "DELETE" => Is(next, "FROM") ? NextToken(batch, ref i) : next,
            "TRUNCATE" or "CREATE" => Is(next, "TABLE") ? NextToken(batch, ref i) : null,
            "DROP" => Is(next, "TABLE") ? DropTarget(batch, ref i) : null,
            _ => null,
        };
    }

    /// <summary>The one table of DROP TABLE [IF EXISTS] …, or null. DROP TABLE #a, dbo.b drops a real table too.</summary>
    private static string? DropTarget(string batch, ref int i)
    {
        string target = NextToken(batch, ref i);
        if (Is(target, "IF"))
        {
            if (!Is(NextToken(batch, ref i), "EXISTS"))
            {
                return null;
            }

            target = NextToken(batch, ref i);
        }

        return NextIsComma(batch, i) ? null : target;
    }

    /// <summary>
    /// Whether FROM follows, outside parentheses, before the statement's <c>;</c> or the end of the batch. UPDATE #a …
    /// FROM dbo.t AS #a and DELETE #a FROM dbo.t AS #a write dbo.t, because the target names the alias. T-SQL needs no
    /// <c>;</c> between statements, so a FROM of the next statement counts too, unless a <c>;</c> ends this one.
    /// </summary>
    private static bool HasFromClause(string batch, int from)
    {
        int depth = 0;
        for (int i = from; i < batch.Length; i++)
        {
            switch (batch[i])
            {
                case '(':
                    depth++;
                    break;
                case ')':
                    if (--depth < 0)
                    {
                        return false;
                    }

                    break;
                case ';' when depth == 0:
                    return false;
                default:
                    if (depth == 0 && IsWordAt(batch, i, "FROM"))
                    {
                        return true;
                    }

                    break;
            }
        }

        return false;
    }

    private static bool IsWordAt(string text, int i, string word) =>
        string.Compare(text, i, word, 0, word.Length, StringComparison.OrdinalIgnoreCase) == 0 &&
        (i == 0 || !SqlText.IsIdentifierChar(text[i - 1], SqlDialect.TSql)) &&
        (i + word.Length >= text.Length || !SqlText.IsIdentifierChar(text[i + word.Length], SqlDialect.TSql));

    /// <summary>A name with no quotes that starts with a letter or _, which no collation can match to a #name.</summary>
    private static bool IsPlainName(string name) => name.Length > 0 && (char.IsLetter(name[0]) || name[0] == '_');

    /// <summary>The first name of the text, dots included (app.rename_item), after white space and any of
    /// <paramref name="skip"/>.</summary>
    private static string FirstName(string text, string skip)
    {
        int i = 0;
        while (i < text.Length && (char.IsWhiteSpace(text[i]) || skip.Contains(text[i])))
        {
            i++;
        }

        int start = i;
        while (i < text.Length && (SqlText.IsIdentifierChar(text[i], SqlDialect.TSql) || text[i] == '.'))
        {
            i++;
        }

        return text[start..i];
    }

    /// <summary>The next run of identifier characters after white space, or "" when something else comes first.</summary>
    private static string NextToken(string text, ref int i)
    {
        while (i < text.Length && char.IsWhiteSpace(text[i]))
        {
            i++;
        }

        int start = i;
        while (i < text.Length && SqlText.IsIdentifierChar(text[i], SqlDialect.TSql))
        {
            i++;
        }

        return text[start..i];
    }

    private static bool NextIsComma(string text, int i)
    {
        while (i < text.Length && char.IsWhiteSpace(text[i]))
        {
            i++;
        }

        return i < text.Length && text[i] == ',';
    }

    private static bool IsSessionTable(string token) => token.Length > 1 && (token[0] == '#' || token[0] == '@');

    private static bool Is(string token, string keyword) => token.Equals(keyword, StringComparison.OrdinalIgnoreCase);

    /// <summary>A word that reads as a statement keyword (all letters), not a procedure name like sp_rename.</summary>
    private static bool IsKeywordLike(string word) => word.All(char.IsLetter);

    /// <summary>A matched phrase in capitals with single spaces: "BEGIN TRAN".</summary>
    private static string Normalize(string phrase) =>
        string.Join(' ', phrase.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();

    /// <summary>Null when the statement is a read; otherwise why it isn't.</summary>
    private static string? PostgresReason(string statement)
    {
        string first = FirstWord(statement, skip: "(");
        if (!PostgresReadStarts.Contains(first, StringComparer.OrdinalIgnoreCase))
        {
            string hint = first.Equals("EXPLAIN", StringComparison.OrdinalIgnoreCase) ? " (explain_query shows a plan)" : "";
            return $"starts with {Describe(first)}{hint}";
        }

        Match write = PostgresWriteWords().Match(statement);
        if (write.Success)
        {
            return $"holds {write.Value.ToUpperInvariant()}";
        }

        Match share = PostgresForShare().Match(statement);
        if (share.Success)
        {
            return "holds FOR SHARE, which locks rows";
        }

        return null;
    }

    /// <summary>The first word of the statement, after white space and any of <paramref name="skip"/>.</summary>
    internal static string FirstWord(string statement, string skip)
    {
        int i = 0;
        while (i < statement.Length && (char.IsWhiteSpace(statement[i]) || skip.Contains(statement[i])))
        {
            i++;
        }

        int start = i;
        while (i < statement.Length && (char.IsLetter(statement[i]) || statement[i] == '_'))
        {
            i++;
        }

        return statement[start..i];
    }

    private static string Describe(string word) => word.Length == 0 ? "no keyword" : word.ToUpperInvariant();
}
