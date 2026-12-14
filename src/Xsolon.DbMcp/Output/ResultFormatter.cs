using System;
using System.Collections;
using System.Collections.Generic;
using System.Data.Common;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlTypes;
using Xsolon.DbMcp.Configuration;
using Xsolon.DbMcp.Connections;

namespace Xsolon.DbMcp.Output;

/// <summary>
/// A reply that stops at a size. Content goes in until the next line would pass the limit; a reserve at the end is
/// kept for the notes that say where and why it stopped, so the whole reply never passes MaxOutputChars.
/// </summary>
internal sealed class OutputBuilder
{
    internal const int NoteReserve = 600;

    private readonly StringBuilder _content = new();
    private readonly StringBuilder _notes = new();
    private readonly int _maxChars;

    public OutputBuilder(int maxChars)
    {
        _maxChars = Math.Max(maxChars, NoteReserve * 2);
    }

    /// <summary>The content limit was reached: nothing more goes in, and the caller says where it stopped.</summary>
    public bool IsFull { get; private set; }

    public bool TryAppendLine(string line)
    {
        if (IsFull)
        {
            return false;
        }

        if (_content.Length + line.Length + 1 > _maxChars - NoteReserve)
        {
            IsFull = true;
            return false;
        }

        _content.Append(line).Append('\n');
        return true;
    }

    /// <summary>A note at the end. Notes share the reserve; one that doesn't fit is cut.</summary>
    public void AppendNote(string note)
    {
        int room = NoteReserve - _notes.Length - 1;
        if (room <= 1)
        {
            return;
        }

        _notes.Append(note.Length <= room ? note : note[..(room - 1)] + "…").Append('\n');
    }

    public override string ToString()
    {
        string text = _notes.Length == 0 ? _content.ToString() : _content.ToString() + "\n" + _notes;
        return text.TrimEnd('\n');
    }
}

/// <summary>Turns result sets into Markdown tables within the limits: rows per set, characters per cell, and
/// characters per reply.</summary>
internal sealed class ResultFormatter
{
    public ResultFormatter(LimitSettings limits)
    {
        Limits = limits;
    }

    public LimitSettings Limits { get; }

    public OutputBuilder NewOutput() => new(Limits.MaxOutputChars);

    /// <summary>
    /// Writes every result set the reader holds. Rows past <see cref="ExecuteOptions.MaxRows"/> are read and
    /// dropped (the statements still run to the end); once the reply is full, sets are still read so the batch
    /// finishes, and a note says where it stopped. Returns the number of result sets.
    /// </summary>
    public async Task<int> WriteResultSetsAsync(DbDataReader reader, ExecuteOptions options, OutputBuilder output, CancellationToken cancellationToken)
    {
        int set = 0;
        do
        {
            if (reader.FieldCount == 0)
            {
                continue;
            }

            set++;
            string[] headers = Enumerable.Range(0, reader.FieldCount).Select(i => EscapeCell(reader.GetName(i))).ToArray();
            var rows = new List<string[]>();
            bool more = false;
            bool cut = false;
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (rows.Count >= options.MaxRows)
                {
                    more = true;
                    break;
                }

                var cells = new string[reader.FieldCount];
                for (int i = 0; i < reader.FieldCount; i++)
                {
                    cells[i] = ReadCell(reader, i, options.MaxCellLength, ref cut);
                }

                rows.Add(cells);
            }

            if (output.IsFull)
            {
                continue;
            }

            string count = more
                ? $"first {rows.Count} rows; more rows were not shown (add LIMIT/TOP, or raise maxRows up to {Limits.MaxRowsCeiling})"
                : rows.Count == 1 ? "1 row" : $"{rows.Count} rows";
            output.TryAppendLine($"Result set {set}: {count}");
            WriteTable(output, headers, rows, out int written);
            if (output.IsFull)
            {
                output.AppendNote($"Output stopped at {Limits.MaxOutputCharsText} characters, in result set {set} after row {written} of {rows.Count}. Narrow the query, select fewer columns or lower maxCellLength.");
            }
            else
            {
                output.TryAppendLine("");
            }

            if (cut)
            {
                output.AppendNote($"Values longer than {options.MaxCellLength} characters were cut (…); pass maxCellLength, up to {Limits.MaxOutputChars}, to see more.");
            }
        }
        while (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false));

        return set;
    }

    /// <summary>A table from rows already read (catalog queries, describe_object).</summary>
    public static void WriteTable(OutputBuilder output, IReadOnlyList<string> headers, IReadOnlyList<string[]> rows, out int written)
    {
        written = 0;
        if (!output.TryAppendLine("| " + string.Join(" | ", headers) + " |"))
        {
            return;
        }

        if (!output.TryAppendLine("|" + string.Concat(Enumerable.Repeat(" --- |", headers.Count))))
        {
            return;
        }

        foreach (string[] row in rows)
        {
            if (!output.TryAppendLine("| " + string.Join(" | ", row) + " |"))
            {
                return;
            }

            written++;
        }
    }

    /// <summary>Reads every row of the current result set into escaped cells. Catalog listings pass
    /// <paramref name="nullAs"/> "" (an empty default or comment); query results keep NULL, which differs from ''.</summary>
    public static async Task<(string[] Headers, List<string[]> Rows)> ReadAllAsync(
        DbDataReader reader, int maxRows, int maxCellLength, CancellationToken cancellationToken, string nullAs = "NULL")
    {
        string[] headers = Enumerable.Range(0, reader.FieldCount).Select(i => EscapeCell(reader.GetName(i))).ToArray();
        var rows = new List<string[]>();
        bool cut = false;
        while (rows.Count < maxRows && await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var cells = new string[reader.FieldCount];
            for (int i = 0; i < reader.FieldCount; i++)
            {
                cells[i] = ReadCell(reader, i, maxCellLength, ref cut, nullAs);
            }

            rows.Add(cells);
        }

        return (headers, rows);
    }

    private static string ReadCell(DbDataReader reader, int ordinal, int maxCellLength, ref bool cut, string nullAs = "NULL")
    {
        object? value;
        try
        {
            value = reader.IsDBNull(ordinal) ? null : reader.GetValue(ordinal);
        }
        catch (Exception ex) when (ex is InvalidCastException or NotSupportedException or OverflowException or ArgumentException
                                       or System.IO.FileNotFoundException or System.IO.FileLoadException)
        {
            // A type the provider can't map: an extension's type on Postgres, or a SQL Server CLR type (hierarchyid,
            // geography, geometry), whose assembly SqlClient tries to load and doesn't find. The agent can cast it to text.
            return EscapeCell($"<{reader.GetDataTypeName(ordinal)}: unreadable here; cast it to text>");
        }

        if (value is null)
        {
            return nullAs;
        }

        string text = FormatValue(value, maxCellLength, out bool wasCut);
        cut |= wasCut;
        return EscapeCell(text);
    }

    /// <summary>A value as text: NULL for null, ISO dates, invariant numbers, 0x hex for bytes, {…} for arrays, […] for
    /// SQL Server vectors. Cut to <paramref name="maxLength"/> characters with "…".</summary>
    public static string FormatValue(object? value, int maxLength, out bool cut)
    {
        string text = value switch
        {
            null or DBNull => "NULL",
            string s => s,
            bool b => b ? "true" : "false",
            // A UTC DateTime (Postgres timestamptz) says so; one without a zone (timestamp, SQL Server datetime) doesn't.
            DateTime dt => dt.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture) + (dt.Kind == DateTimeKind.Utc ? "Z" : ""),
            DateTimeOffset dto => dto.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFFzzz", CultureInfo.InvariantCulture),
            DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            TimeOnly t => t.ToString("HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture),
            TimeSpan ts => ts.ToString("c", CultureInfo.InvariantCulture),
            byte[] bytes => "0x" + Convert.ToHexString(bytes, 0, Math.Min(bytes.Length, Math.Max(1, maxLength / 2))) + (bytes.Length > maxLength / 2 ? "…" : ""),
            BitArray bits => string.Concat(bits.Cast<bool>().Select(x => x ? '1' : '0')),
            IDictionary dictionary => "{" + string.Join(", ", dictionary.Keys.Cast<object>().Select(k => $"{FormatValue(k, int.MaxValue, out _)}={FormatValue(dictionary[k], int.MaxValue, out _)}")) + "}",
            Array array => "{" + string.Join(",", array.Cast<object?>().Select(x => FormatValue(x, int.MaxValue, out _))) + "}",
            // A SQL Server vector. SqlClient gives a float16 one as SqlVector<Half> only when the server sends it in
            // binary; otherwise it is the server's own JSON text, a string.
            SqlVector<float> vector => vector.IsNull ? "NULL" : JsonArray(vector.Memory.Span),
            SqlVector<Half> vector => vector.IsNull ? "NULL" : JsonArray(vector.Memory.Span),
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? "",
        };

        if (text.Length > maxLength && value is not byte[])
        {
            cut = true;
            return text[..maxLength] + "…";
        }

        cut = value is byte[] b2 && b2.Length > maxLength / 2;
        return text;
    }

    /// <summary>A vector's numbers as the JSON array SQL Server reads in CAST: [1,2,3], each number invariant and as
    /// short as it can be while it still reads back as the same value.</summary>
    private static string JsonArray<T>(ReadOnlySpan<T> values) where T : IFormattable
    {
        var text = new StringBuilder("[");
        for (int i = 0; i < values.Length; i++)
        {
            if (i > 0)
            {
                text.Append(',');
            }

            text.Append(values[i].ToString(null, CultureInfo.InvariantCulture));
        }

        return text.Append(']').ToString();
    }

    /// <summary>Keeps a value inside its table cell: pipes escaped, line breaks shown as \n.</summary>
    public static string EscapeCell(string text) =>
        text.Replace("|", "\\|", StringComparison.Ordinal)
            .Replace("\r\n", "\\n", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal)
            .Replace("\r", "\\n", StringComparison.Ordinal);
}
