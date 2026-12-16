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

/// <summary>How much a note matters when the reserve can't hold every note.</summary>
internal enum NoteWeight
{
    /// <summary>A line of what the server said: its messages, notices and PRINT output. Left out first.</summary>
    Detail,

    /// <summary>Where the reply stopped, what was cut, the rows affected.</summary>
    Normal,

    /// <summary>What became of a transaction the batch left open. Never left out.</summary>
    Essential,
}

/// <summary>
/// A reply that stops at a size. Content goes in until the next line would pass the limit; a reserve at the end is
/// kept for the notes that say where and why it stopped, so the whole reply never passes MaxOutputChars.
/// </summary>
internal sealed class OutputBuilder
{
    internal const int NoteReserve = 600;

    /// <summary>The room kept for the line that says how many notes were left out.</summary>
    private const int LeftOutRoom = 40;

    /// <summary>A note that doesn't fit is cut to the room left when at least this much is left, and left out
    /// otherwise.</summary>
    private const int ShortestCut = 40;

    private readonly StringBuilder _content = new();
    private readonly List<(string Text, NoteWeight Weight)> _notes = [];
    private readonly int _maxChars;

    public OutputBuilder(int maxChars)
    {
        _maxChars = Math.Max(maxChars, NoteReserve * 2);
    }

    /// <summary>The content limit was reached: nothing more goes in, and the caller says where it stopped.</summary>
    public bool IsFull { get; private set; }

    /// <summary>The characters content may still take, its line break included.</summary>
    public int Room => _maxChars - NoteReserve - _content.Length;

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

    /// <summary>A note at the end. Notes share the reserve: see <see cref="Notes"/> for which are kept.</summary>
    public void AppendNote(string note, NoteWeight weight = NoteWeight.Normal) => _notes.Add((note, weight));

    public override string ToString()
    {
        string notes = Notes();
        string text = notes.Length == 0 ? _content.ToString() : _content.ToString() + "\n" + notes;
        return text.TrimEnd('\n');
    }

    /// <summary>
    /// The notes that fit the reserve, in the order they were given. When they don't all fit, the essential ones go
    /// in first, then the normal ones, then the details, and a last line says how many were left out. A note that
    /// doesn't fit is cut to the room left, if that is enough to read, and left out otherwise. An essential note is
    /// short, so they all fit.
    /// </summary>
    private string Notes()
    {
        if (_notes.Sum(n => n.Text.Length + 1) <= NoteReserve)
        {
            return string.Concat(_notes.Select(n => n.Text + "\n"));
        }

        var kept = new string?[_notes.Count];
        int room = NoteReserve - LeftOutRoom;
        foreach (NoteWeight weight in new[] { NoteWeight.Essential, NoteWeight.Normal, NoteWeight.Detail })
        {
            for (int i = 0; i < _notes.Count; i++)
            {
                (string text, NoteWeight w) = _notes[i];
                if (w != weight)
                {
                    continue;
                }

                if (text.Length + 1 <= room)
                {
                    kept[i] = text;
                    room -= text.Length + 1;
                }
                else if (room >= ShortestCut || weight == NoteWeight.Essential)
                {
                    kept[i] = text[..Math.Max(0, Math.Min(text.Length, room - 2))] + "…";
                    room -= kept[i]!.Length + 1;
                }
            }
        }

        int left = kept.Count(k => k is null);
        var notes = new StringBuilder();
        foreach (string? text in kept)
        {
            if (text is not null)
            {
                notes.Append(text).Append('\n');
            }
        }

        if (left > 0)
        {
            notes.Append(left == 1 ? "(1 more note didn't fit.)" : $"({left} more notes didn't fit.)").Append('\n');
        }

        return notes.ToString();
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
            // The first result set has the reply to itself, so a first row that doesn't fit is too wide for any reply
            // of this size, and a smaller maxCellLength is what fits. A later one may only have met what earlier sets left.
            bool rowTooWide = output.IsFull && set == 1 && written == 0 && rows.Count > 0;
            if (output.IsFull)
            {
                output.AppendNote(rowTooWide
                    ? $"Output stopped at {Limits.MaxOutputCharsText} characters, in result set {set}: its first row is wider than the room left in the reply. {FirstRowAdvice(output.Room, headers.Length, options.MaxCellLength)}"
                    : $"Output stopped at {Limits.MaxOutputCharsText} characters, in result set {set} after row {written} of {rows.Count}. Narrow the query, select fewer columns or lower maxCellLength.");
            }
            else
            {
                output.TryAppendLine("");
            }

            if (cut && !rowTooWide)
            {
                output.AppendNote(options.MaxCellLength < Limits.CellLengthCeiling
                    ? $"Values longer than {options.MaxCellLength} characters were cut (…); pass maxCellLength, up to {Limits.CellLengthCeiling}, to see more."
                    : $"Values longer than {options.MaxCellLength} characters were cut (…), the longest a value can be in a reply of {Limits.MaxOutputCharsText} characters.");
            }
        }
        while (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false));

        return set;
    }

    /// <summary>
    /// What to pass when a result set's first row doesn't fit the room left: the largest maxCellLength at which a row
    /// of this many values does, when that is below the one the call used. A row is "| ", its values (each with its cut
    /// mark), " | " between them, " |" and a line break. A value that escaping lengthens can still need a little less.
    /// </summary>
    internal static string FirstRowAdvice(int room, int columns, int maxCellLength)
    {
        int fit = (room - 3 * columns - 2) / columns - 1;
        return fit >= 1 && fit < maxCellLength
            ? $"Pass maxCellLength {fit} or less, or select fewer columns."
            : "Select fewer columns.";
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
