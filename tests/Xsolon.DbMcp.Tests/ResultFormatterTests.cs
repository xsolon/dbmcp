using System;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlTypes;
using Xsolon.DbMcp.Configuration;
using Xsolon.DbMcp.Connections;
using Xsolon.DbMcp.Output;
using Xunit;

namespace Xsolon.DbMcp.Tests;

public class ResultFormatterTests
{
    private static DataTable Table(int rows, Func<int, object?> value)
    {
        var table = new DataTable();
        table.Columns.Add("id", typeof(int));
        table.Columns.Add("value", typeof(object));
        for (int i = 1; i <= rows; i++)
        {
            table.Rows.Add(i, value(i) ?? DBNull.Value);
        }

        return table;
    }

    private static async Task<string> Format(DbDataReader reader, ExecuteOptions options, LimitSettings? limits = null)
    {
        var formatter = new ResultFormatter(limits ?? new LimitSettings());
        OutputBuilder output = formatter.NewOutput();
        await formatter.WriteResultSetsAsync(reader, options, output, CancellationToken.None);
        return output.ToString();
    }

    [Fact]
    public async Task A_result_set_is_a_markdown_table()
    {
        string text = await Format(Table(2, i => "v" + i).CreateDataReader(), new ExecuteOptions(200, 500, 90));

        Assert.Equal(
            "Result set 1: 2 rows\n| id | value |\n| --- | --- |\n| 1 | v1 |\n| 2 | v2 |",
            text);
    }

    [Fact]
    public async Task Rows_past_max_rows_are_dropped_with_a_note()
    {
        string text = await Format(Table(10, i => i).CreateDataReader(), new ExecuteOptions(3, 500, 90));

        Assert.Contains("Result set 1: first 3 rows; more rows were not shown", text);
        Assert.Contains("| 3 | 3 |", text);
        Assert.DoesNotContain("| 4 | 4 |", text);
    }

    [Fact]
    public async Task Every_result_set_is_shown()
    {
        using var reader = new DataTableReader([Table(1, _ => "a"), Table(2, _ => "b")]);

        string text = await Format(reader, new ExecuteOptions(200, 500, 90));

        Assert.Contains("Result set 1: 1 row", text);
        Assert.Contains("Result set 2: 2 rows", text);
    }

    [Fact]
    public async Task A_long_value_is_cut_and_the_reply_says_so()
    {
        string text = await Format(Table(1, _ => new string('x', 50)).CreateDataReader(), new ExecuteOptions(200, 10, 90));

        Assert.Contains("| xxxxxxxxxx… |", text);
        Assert.Contains("Values longer than 10 characters were cut", text);
    }

    [Fact]
    public async Task The_reply_stops_at_max_output_chars_and_says_where()
    {
        var limits = new LimitSettings { MaxOutputChars = 3000 };

        string text = await Format(Table(1000, i => "row " + i).CreateDataReader(), new ExecuteOptions(1000, 500, 90), limits);

        Assert.True(text.Length <= 3000, $"{text.Length} characters");
        Assert.Contains("Output stopped at 3,000 characters, in result set 1 after row", text);
    }

    [Fact]
    public async Task Values_are_shown_plainly()
    {
        var table = new DataTable();
        foreach (string name in new[] { "null", "text", "bool", "date", "bytes", "array", "decimal" })
        {
            table.Columns.Add(name, typeof(object));
        }

        table.Rows.Add(
            DBNull.Value,
            "a|b\nc",
            true,
            new DateTime(2026, 11, 16, 9, 30, 0),
            new byte[] { 0xDE, 0xAD },
            new[] { 1, 2 },
            1.50m);

        string text = await Format(table.CreateDataReader(), new ExecuteOptions(200, 500, 90));

        Assert.Contains("| NULL | a\\|b\\nc | true | 2026-11-16 09:30:00 | 0xDEAD | {1,2} | 1.50 |", text);
    }

    [Fact]
    public void A_utc_time_says_so_and_one_without_a_zone_does_not()
    {
        Assert.Equal("2026-11-16 21:57:40.263167Z", ResultFormatter.FormatValue(new DateTime(2026, 11, 16, 21, 57, 40, DateTimeKind.Utc).AddTicks(2631670), 500, out _));
        Assert.Equal("2026-11-16 21:57:40", ResultFormatter.FormatValue(new DateTime(2026, 11, 16, 21, 57, 40, DateTimeKind.Unspecified), 500, out _));
        Assert.Equal("2026-11-16 21:57:40-05:00", ResultFormatter.FormatValue(new DateTimeOffset(2026, 11, 16, 21, 57, 40, TimeSpan.FromHours(-5)), 500, out _));
    }

    [Fact]
    public void Bytes_are_cut_by_length()
    {
        string text = ResultFormatter.FormatValue(Enumerable.Repeat((byte)0xAB, 100).ToArray(), 8, out bool cut);

        Assert.Equal("0xABABABAB…", text);
        Assert.True(cut);
    }

    [Fact]
    public void A_vector_is_the_JSON_array_that_SQL_Server_casts_from()
    {
        Assert.Equal("[1,2,3]", ResultFormatter.FormatValue(new SqlVector<float>(new float[] { 1, 2, 3 }), 500, out bool cut));
        Assert.Equal("[0.5,-1.25]", ResultFormatter.FormatValue(new SqlVector<float>(new[] { 0.5f, -1.25f }), 500, out _));
        Assert.False(cut);
    }

    [Fact]
    public void A_vector_number_is_invariant_and_as_short_as_reads_back()
    {
        CultureInfo culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
        try
        {
            string text = ResultFormatter.FormatValue(new SqlVector<float>(new[] { 0.1f, 3.1415927f, 1e-7f, 100000f }), 500, out _);

            Assert.Equal("[0.1,3.1415927,1E-07,100000]", text);
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }

    [Fact]
    public void A_float16_vector_shows_its_values_too()
    {
        var vector = new SqlVector<Half>(new[] { (Half)0.5, (Half)(-1.25), (Half)0.1 });

        Assert.Equal("[0.5,-1.25,0.1]", ResultFormatter.FormatValue(vector, 500, out _));
    }

    [Fact]
    public void A_null_vector_is_NULL()
    {
        Assert.Equal("NULL", ResultFormatter.FormatValue(SqlVector<float>.CreateNull(3), 500, out _));
    }

    [Fact]
    public async Task A_long_vector_is_cut_like_any_other_value()
    {
        var vector = new SqlVector<float>(Enumerable.Range(1, 20).Select(i => (float)i).ToArray());

        string text = await Format(Table(1, _ => vector).CreateDataReader(), new ExecuteOptions(200, 10, 90));

        Assert.Contains("| 1 | [1,2,3,4,5… |", text);
        Assert.Contains("Values longer than 10 characters were cut", text);
    }

    /// <summary>Issue 31: notes share a reserve, and those given last were dropped first, so twenty messages could push
    /// out the note that the batch left a transaction open. That note is never left out, and the server's messages go
    /// first.</summary>
    [Fact]
    public void When_notes_dont_all_fit_the_essential_ones_stay_and_the_details_go_first()
    {
        var output = new OutputBuilder(2000);
        while (output.TryAppendLine(new string('x', 100)))
        {
        }

        output.AppendNote("Output stopped at 2,000 characters, in result set 1 after row 13 of 50.");
        output.AppendNote("Messages:", NoteWeight.Detail);
        for (int i = 1; i <= 20; i++)
        {
            output.AppendNote($"- message {i:00} " + new string('m', 80), NoteWeight.Detail);
        }

        output.AppendNote("This batch left a transaction open; it was rolled back.", NoteWeight.Essential);
        string text = output.ToString();
        string notes = text[(text.LastIndexOf('x') + 2)..];

        Assert.True(text.Length <= 2000, $"{text.Length} characters");
        Assert.True(notes.Length <= OutputBuilder.NoteReserve, $"{notes.Length} characters of notes");
        Assert.StartsWith("\nOutput stopped at 2,000 characters", notes);
        Assert.Contains("\nMessages:\n- message 01 ", notes);
        Assert.Contains("\nThis batch left a transaction open; it was rolled back.\n", notes);
        Assert.DoesNotContain("message 20", notes);
        Assert.EndsWith(" more notes didn't fit.)", notes);
        Assert.True(notes.IndexOf("message 01", StringComparison.Ordinal) < notes.IndexOf("left a transaction open", StringComparison.Ordinal),
            "the notes keep the order they were given in");
    }

    [Fact]
    public void Notes_that_fit_are_kept_whole_and_in_order()
    {
        var output = new OutputBuilder(2000);
        output.TryAppendLine("content");
        output.AppendNote("Messages:", NoteWeight.Detail);
        output.AppendNote("- hello", NoteWeight.Detail);
        output.AppendNote("This batch left a transaction open; it was rolled back.", NoteWeight.Essential);
        output.AppendNote("Rows affected: 1.");

        Assert.Equal(
            "content\n\nMessages:\n- hello\nThis batch left a transaction open; it was rolled back.\nRows affected: 1.",
            output.ToString());
    }

    /// <summary>Issue 31's repro: MaxOutputChars 2,000 and a 3,000-character value. The row didn't fit, and the advice
    /// was a maxCellLength "up to 2000", which can never fit. maxCellLength now stops at the longest value a reply can
    /// show, so that row shows, cut.</summary>
    [Fact]
    public async Task A_value_longer_than_the_reply_is_cut_to_what_fits()
    {
        var limits = new LimitSettings { MaxOutputChars = 2000 };
        var table = new DataTable();
        table.Columns.Add("y", typeof(string));
        table.Rows.Add(new string('y', 3000));

        string text = await Format(table.CreateDataReader(), new ExecuteOptions(200, limits.CellLengthCeiling, 90), limits);

        Assert.Equal(1300, limits.CellLengthCeiling);
        Assert.Contains("| " + new string('y', 1300) + "… |", text);
        Assert.Contains("Values longer than 1300 characters were cut (…), the longest a value can be in a reply of 2,000 characters.", text);
        Assert.DoesNotContain("Output stopped", text);
    }

    /// <summary>A first row of several long values can still be too wide at that ceiling: the advice is a maxCellLength
    /// at which it fits, and one more doesn't.</summary>
    [Fact]
    public async Task A_first_row_wider_than_the_reply_says_which_maxCellLength_fits()
    {
        var limits = new LimitSettings { MaxOutputChars = 2000 };
        var table = new DataTable();
        foreach (string name in new[] { "a", "b", "c" })
        {
            table.Columns.Add(name, typeof(string));
        }

        table.Rows.Add(new string('a', 3000), new string('b', 3000), new string('c', 3000));

        string wide = await Format(table.CreateDataReader(), new ExecuteOptions(200, limits.CellLengthCeiling, 90), limits);
        string advice = wide.Split('\n').Single(l => l.StartsWith("Output stopped", StringComparison.Ordinal));
        int fit = int.Parse(advice.Split("Pass maxCellLength ")[1].Split(' ')[0], CultureInfo.InvariantCulture);
        string fits = await Format(table.CreateDataReader(), new ExecuteOptions(200, fit, 90), limits);
        string tooWide = await Format(table.CreateDataReader(), new ExecuteOptions(200, fit + 1, 90), limits);

        Assert.Equal(
            "Output stopped at 2,000 characters, in result set 1: its first row is wider than the room left in the reply. " +
            $"Pass maxCellLength {fit} or less, or select fewer columns.",
            advice);
        Assert.DoesNotContain("Values longer than", wide);
        Assert.Contains($"| {new string('a', fit)}… | {new string('b', fit)}… | {new string('c', fit)}… |", fits);
        Assert.Contains($"Values longer than {fit} characters were cut (…); pass maxCellLength, up to 1300, to see more.", fits);
        Assert.Contains("its first row is wider than the room left", tooWide);
    }

    [Fact]
    public async Task Cut_values_advise_no_more_than_the_longest_a_reply_can_show()
    {
        var limits = new LimitSettings { MaxOutputChars = 2000 };

        string some = await Format(Table(1, _ => new string('v', 100)).CreateDataReader(), new ExecuteOptions(200, 10, 90), limits);
        var oneColumn = new DataTable();
        oneColumn.Columns.Add("v", typeof(string));
        oneColumn.Rows.Add(new string('v', 3000));
        string most = await Format(oneColumn.CreateDataReader(), new ExecuteOptions(200, 1300, 90), limits);

        Assert.Contains("Values longer than 10 characters were cut (…); pass maxCellLength, up to 1300, to see more.", some);
        Assert.Contains("Values longer than 1300 characters were cut (…), the longest a value can be in a reply of 2,000 characters.", most);
    }

    /// <summary>A later result set meets only the room the earlier ones left, so its advice is the old one.</summary>
    [Fact]
    public async Task A_later_result_set_that_doesnt_fit_says_where_it_stopped()
    {
        var limits = new LimitSettings { MaxOutputChars = 2000 };
        DataTable first = Table(12, i => new string('a', 90));
        DataTable second = Table(5, i => new string('b', 400));

        string text = await Format(new DataTableReader([first, second]), new ExecuteOptions(200, 500, 90), limits);

        Assert.Contains("Output stopped at 2,000 characters, in result set 2 after row 0 of 5. Narrow the query, select fewer columns or lower maxCellLength.", text);
        Assert.DoesNotContain("first row is wider", text);
    }

    [Theory]
    [InlineData(400, 1, 500, "Pass maxCellLength 394 or less, or select fewer columns.")]
    [InlineData(1000, 4, 500, "Pass maxCellLength 245 or less, or select fewer columns.")]
    [InlineData(1000, 1, 300, "Select fewer columns.")]
    [InlineData(100, 40, 500, "Select fewer columns.")]
    public void The_first_row_advice_is_a_maxCellLength_that_fits(int room, int columns, int maxCellLength, string said)
    {
        Assert.Equal(said, ResultFormatter.FirstRowAdvice(room, columns, maxCellLength));
    }

    [Fact]
    public void The_reply_never_passes_its_limit_even_with_notes()
    {
        var output = new OutputBuilder(2000);
        while (output.TryAppendLine(new string('x', 100)))
        {
        }

        output.AppendNote(new string('n', 5000));
        output.AppendNote("another note");

        Assert.True(output.ToString().Length <= 2000);
    }
}
