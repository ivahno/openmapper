#nullable enable

using System;
using System.Collections.Generic;
using Microsoft.Data.SqlClient;

namespace OpenAutoMapper.Sql;

/// <summary>
/// Guards generated readers against schema drift that happened after the build: they read columns
/// by position, so a changed result shape must fail loudly instead of returning wrong data.
/// </summary>
public static class SqlShape
{
    public static void Verify(SqlDataReader reader, IReadOnlyList<string> expectedColumns, string query)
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
            : $"Query '{query}' returned column '{actual}' where its generated reader expects '{expected}'. The schema changed after the build; rebuild and run the schema check.";
}
