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
    /// case-insensitively, then also ignoring underscores, so a snake_case column item_id meets a member ItemId).
    /// A missing or ambiguous column throws <see cref="ShapeMismatchException"/>; generated readers then read by
    /// position, so a reordered result still maps correctly.
    /// </summary>
    public static int[] ResolveOrdinals(DbDataReader reader, IReadOnlyList<string> expectedColumns, string query)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(expectedColumns);

        var count = expectedColumns.Count;
        if (count == 0)
        {
            return Array.Empty<int>();
        }

        var fieldCount = reader.FieldCount;
        var ordinals = new int[count];
        Dictionary<string, int>? lookup = null;

        for (var i = 0; i < count; i++)
        {
            var expected = expectedColumns[i];

            // Fast path: columns are already in the expected position (zero extra allocations, O(N)).
            if (i < fieldCount && string.Equals(reader.GetName(i), expected, StringComparison.OrdinalIgnoreCase))
            {
                ordinals[i] = i;
                continue;
            }

            // Build the field-name index once on the first out-of-order column so GetName() is never called O(M*N) times.
            if (lookup is null)
            {
                lookup = new Dictionary<string, int>(fieldCount, StringComparer.OrdinalIgnoreCase);
                for (var field = 0; field < fieldCount; field++)
                {
                    lookup.TryAdd(reader.GetName(field), field);
                }
            }

            if (!lookup.TryGetValue(expected, out var ordinal) && !TryWithoutUnderscores(reader, expected, out ordinal))
            {
                throw new ShapeMismatchException(query, count, fieldCount, expected, null);
            }

            ordinals[i] = ordinal;
        }

        return ordinals;
    }

    // The single field whose name equals expected once underscores are ignored (case-insensitive); not found when none or several.
    private static bool TryWithoutUnderscores(DbDataReader reader, string expected, out int ordinal)
    {
        ordinal = -1;
        for (var field = 0; field < reader.FieldCount; field++)
        {
            if (EqualsIgnoringUnderscores(reader.GetName(field), expected))
            {
                if (ordinal >= 0)
                {
                    ordinal = -1;
                    return false;
                }

                ordinal = field;
            }
        }

        return ordinal >= 0;
    }

    // Case-insensitive comparison that skips '_' on both sides, without allocating.
    private static bool EqualsIgnoringUnderscores(string a, string b)
    {
        int i = 0, j = 0;
        while (true)
        {
            while (i < a.Length && a[i] == '_')
            {
                i++;
            }

            while (j < b.Length && b[j] == '_')
            {
                j++;
            }

            if (i == a.Length || j == b.Length)
            {
                return i == a.Length && j == b.Length;
            }

            if (char.ToUpperInvariant(a[i]) != char.ToUpperInvariant(b[j]))
            {
                return false;
            }

            i++;
            j++;
        }
    }

    /// <summary>Throws <see cref="UnexpectedNullException"/>; typed so a generated reader can use it in an expression.</summary>
    public static T NullColumn<T>(string query, string column) => throw new UnexpectedNullException(query, column);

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

/// <summary>
/// A column the database can't promise is NOT NULL (an expression, an outer join) returned NULL into a member that
/// isn't nullable. Make the member nullable, or make the SQL return a value (<c>coalesce</c>).
/// </summary>
public sealed class UnexpectedNullException : InvalidOperationException
{
    public UnexpectedNullException(string query, string column)
        : base($"Query '{query}' returned NULL in column '{column}', which is read into a member that is not nullable. Make the member nullable or return a value (coalesce).")
    {
        Query = query;
        Column = column;
    }

    public string Query { get; }

    public string Column { get; }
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
