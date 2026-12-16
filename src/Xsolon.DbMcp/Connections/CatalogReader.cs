using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using Xsolon.DbMcp.Output;

namespace Xsolon.DbMcp.Connections;

/// <summary>The catalog reads describe_object makes on every engine: rows, one value, a section table, a definition.
/// Each query goes through the engine's <see cref="IDbEngine.CreateCommand"/>, so its values stay parameters.</summary>
internal static class CatalogReader
{
    /// <summary>What a definition section says when there is none to show.</summary>
    internal const string NoDefinition = "(none: your login may not be allowed to read it)";

    public static async Task<List<object?[]>> ReadRowsAsync(IDbEngine engine, DbConnection connection, SqlQuery query, ExecuteOptions options, CancellationToken cancellationToken)
    {
        await using DbCommand command = engine.CreateCommand(connection, query, options.TimeoutSeconds);
        await using DbDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var rows = new List<object?[]>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var values = new object?[reader.FieldCount];
            for (int i = 0; i < reader.FieldCount; i++)
            {
                values[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            }

            rows.Add(values);
        }

        return rows;
    }

    public static async Task<string?> ScalarAsync(IDbEngine engine, DbConnection connection, SqlQuery query, ExecuteOptions options, CancellationToken cancellationToken)
    {
        await using DbCommand command = engine.CreateCommand(connection, query, options.TimeoutSeconds);
        object? value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value is null or DBNull ? null : Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>A "### heading" and the query's rows as a table, or "(none)".</summary>
    public static async Task WriteSectionAsync(IDbEngine engine, DbConnection connection, string heading, SqlQuery query, ExecuteOptions options, OutputBuilder output, CancellationToken cancellationToken)
    {
        await using DbCommand command = engine.CreateCommand(connection, query, options.TimeoutSeconds);
        await using DbDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        (string[] headers, List<string[]> rows) = await ResultFormatter.ReadAllAsync(reader, options.MaxRows, options.MaxCellLength, cancellationToken, nullAs: "").ConfigureAwait(false);
        output.TryAppendLine("");
        output.TryAppendLine("### " + heading);
        if (rows.Count == 0)
        {
            output.TryAppendLine("(none)");
            return;
        }

        ResultFormatter.WriteTable(output, headers, rows, out _);
    }

    /// <summary>A "### heading" and the definition in a sql block, or <paramref name="missing"/> when there is none.</summary>
    public static void WriteDefinition(OutputBuilder output, string heading, string? definition, string missing = NoDefinition)
    {
        output.TryAppendLine("");
        output.TryAppendLine("### " + heading);
        if (string.IsNullOrWhiteSpace(definition))
        {
            output.TryAppendLine(missing);
            return;
        }

        output.TryAppendLine("```sql");
        foreach (string line in definition.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd().Split('\n'))
        {
            if (!output.TryAppendLine(line))
            {
                return;
            }
        }

        output.TryAppendLine("```");
    }

    /// <summary>The line as content, or as a note of this weight once the content is full.</summary>
    public static void AppendLineOrNote(OutputBuilder output, string line, NoteWeight weight = NoteWeight.Normal)
    {
        if (!output.TryAppendLine(line))
        {
            output.AppendNote(line, weight);
        }
    }
}
