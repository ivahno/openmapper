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
    /// Whether a result column meets a member: their names are equal ignoring case and underscores, so a snake_case
    /// column item_id meets a member ItemId. The rule the PostgreSQL generator, <see cref="ResolveOrdinals"/>,
    /// <c>oam sql verify</c> and scaffolding share.
    /// </summary>
    public static bool NamesMatch(string column, string member)
    {
        ArgumentNullException.ThrowIfNull(column);
        ArgumentNullException.ThrowIfNull(member);
        return SqlColumnNames.Match(column, member);
    }

    /// <summary>
    /// Resolves the position of each expected column once per result set, by <see cref="NamesMatch"/>: the column at
    /// the expected position when it matches, otherwise the column of that name (ignoring case) or else the single
    /// column that matches ignoring underscores. A missing or ambiguous column throws
    /// <see cref="ShapeMismatchException"/>; generated readers then read by position, so a reordered result still maps.
    /// </summary>
    public static int[] ResolveOrdinals(DbDataReader reader, IReadOnlyList<string> expectedColumns, string query)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(expectedColumns);

        if (expectedColumns is string[] array)
        {
            return ResolveOrdinalsArray(reader, array, query);
        }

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

            // Fast path: columns in the expected position, snake_case included (no allocation, O(N)).
            if (i < fieldCount && SqlColumnNames.Match(reader.GetName(i), expected))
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

    private static int[] ResolveOrdinalsArray(DbDataReader reader, string[] expectedColumns, string query)
    {
        var count = expectedColumns.Length;
        if (count == 0)
        {
            return Array.Empty<int>();
        }

        var fieldCount = reader.FieldCount;
        var ordinals = new int[count];
        Dictionary<string, int>? lookup = null;

        for (var i = 0; i < expectedColumns.Length; i++)
        {
            var expected = expectedColumns[i];
            if (i < fieldCount && SqlColumnNames.Match(reader.GetName(i), expected))
            {
                ordinals[i] = i;
                continue;
            }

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

    // The single field whose name matches expected ignoring underscores; not found when none or several.
    private static bool TryWithoutUnderscores(DbDataReader reader, string expected, out int ordinal)
    {
        ordinal = -1;
        for (var field = 0; field < reader.FieldCount; field++)
        {
            if (SqlColumnNames.Match(reader.GetName(field), expected))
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

    /// <summary>Throws <see cref="UnexpectedNullException"/>; typed so a generated reader can use it in an expression.</summary>
    public static T NullColumn<T>(string query, string column) => throw new UnexpectedNullException(query, column);

    public static void Verify(DbDataReader reader, IReadOnlyList<string> expectedColumns, string query)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(expectedColumns);

        if (expectedColumns is string[] array)
        {
            VerifyArray(reader, array, query);
            return;
        }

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

    internal static void VerifyArray(DbDataReader reader, string[] expectedColumns, string query)
    {
        if (reader.FieldCount != expectedColumns.Length)
        {
            throw new ShapeMismatchException(query, expectedColumns.Length, reader.FieldCount, null, null);
        }

        for (var i = 0; i < expectedColumns.Length; i++)
        {
            var actual = reader.GetName(i);
            if (!string.Equals(actual, expectedColumns[i], StringComparison.OrdinalIgnoreCase))
            {
                throw new ShapeMismatchException(query, expectedColumns.Length, reader.FieldCount, expectedColumns[i], actual);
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
