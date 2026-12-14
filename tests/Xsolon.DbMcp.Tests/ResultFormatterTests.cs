using System;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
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
