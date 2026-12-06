#nullable enable

using System;
using System.Collections.Generic;
using System.Data.Common;

namespace OpenAutoMapper.Sql;

/// <summary>
/// Guards generated readers against schema drift that happened after the build: they read columns
/// by position, so a changed result shape must fail loudly instead of returning wrong data.
/// </summary>
public static class SqlShape
{
    /// <summary>
    /// Resolves the position of each expected column once per result set (names compared
    /// case-insensitively). A missing column throws <see cref="ShapeMismatchException"/>; generated
    /// readers then read by position, so a reordered result still maps correctly.
    /// </summary>
    public static int[] ResolveOrdinals(DbDataReader reader, IReadOnlyList<string> expectedColumns, string query)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(expectedColumns);

        var ordinals = new int[expectedColumns.Count];
        for (var i = 0; i < expectedColumns.Count; i++)
        {
            ordinals[i] = -1;
            for (var field = 0; field < reader.FieldCount; field++)
            {
                if (string.Equals(reader.GetName(field), expectedColumns[i], StringComparison.OrdinalIgnoreCase))
                {
                    ordinals[i] = field;
                    break;
                }
            }

            if (ordinals[i] < 0)
            {
                throw new ShapeMismatchException(query, expectedColumns.Count, reader.FieldCount, expectedColumns[i], null);
            }
        }

        return ordinals;
    }

    public static void Verify(DbDataReader reader, IReadOnlyList<string> expectedColumns, string query)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(expectedColumns);

        if (reader.FieldCount != expectedColumns.Count)
        {
            throw new ShapeMismatchException(query, expectedColumns.Count, reader.FieldCount, null, null);
        }

        for (var i = 0; i < expectedColumns.Count; i++)
        {
            var actual = reader.GetName(i);
            if (!string.Equals(actual, expectedColumns[i], StringComparison.OrdinalIgnoreCase))
            {
                throw new ShapeMismatchException(query, expectedColumns.Count, reader.FieldCount, expectedColumns[i], actual);
            }
        }
    }
}

/// <summary>The database returned a result shape the generated reader was not built for.</summary>
public sealed class ShapeMismatchException : InvalidOperationException
{
    public ShapeMismatchException(string query, int expectedColumnCount, int actualColumnCount, string? expectedColumn, string? actualColumn)
        : base(BuildMessage(query, expectedColumnCount, actualColumnCount, expectedColumn, actualColumn))
    {
        Query = query;
        ExpectedColumnCount = expectedColumnCount;
        ActualColumnCount = actualColumnCount;
        ExpectedColumn = expectedColumn;
        ActualColumn = actualColumn;
    }

    public string Query { get; }

    public int ExpectedColumnCount { get; }

    public int ActualColumnCount { get; }

    public string? ExpectedColumn { get; }

    public string? ActualColumn { get; }

    private static string BuildMessage(string query, int expectedCount, int actualCount, string? expected, string? actual) =>
        expected is null
            ? $"Query '{query}' returned {actualCount} columns, but its generated reader expects {expectedCount}. The schema changed after the build; rebuild and run the schema check."
            : actual is null
                ? $"Query '{query}' returned no column '{expected}', which its generated reader expects. The schema changed after the build; rebuild and run the schema check."
                : $"Query '{query}' returned column '{actual}' where its generated reader expects '{expected}'. The schema changed after the build; rebuild and run the schema check.";
}
