using FluentAssertions;
using Xunit;

namespace OpenAutoMapper.OData.Tests;

/// <summary>
/// Conformance review (G6): ge/le with null operands.
/// OData 4.0 errata03 Part 2 §5.1.1.1.4 (ge) and §5.1.1.1.6 (le), verbatim: "If only one operand is null, the operator
/// returns false. If both operands are null, it returns true because null is equal to itself."
/// OData 4.01 Part 2 §5.1.1.1.4/§5.1.1.1.6: "See rules for gt and eq for details", and §5.1.1.1.1: "Each of the special
/// values null, -INF, and INF is equal to itself, and only to itself." The native service answers OData-Version: 4.0.
/// gt and lt stay false with any null operand.
/// </summary>
public class ConformanceG6Tests
{
    private static string Where(string filter)
    {
        var sql = Composer.Sql(Sources.Postgres.All(Composer.Query<TOrder>("$select=Id&$filter=" + filter))).Sql;
        var start = sql.IndexOf(") AS q WHERE ", StringComparison.Ordinal) + ") AS q WHERE ".Length;
        return sql[start..sql.IndexOf(" ORDER BY", StringComparison.Ordinal)];
    }

    [Theory]
    // Controls that already hold: exactly one operand is null.
    [InlineData("Total ge null", "FALSE")]
    [InlineData("Total le null", "FALSE")]
    // Both operands null: true.
    [InlineData("null ge null", "TRUE")]
    [InlineData("null le null", "TRUE")]
    [InlineData("not (null ge null)", "FALSE")]
    // A nullable member against the null literal: true exactly where the member is null (both operands null).
    [InlineData("Note ge null", "q.\"note\" IS NULL")]
    [InlineData("Ratio le null", "q.\"ratio\" IS NULL")]
    [InlineData("null le Note", "q.\"note\" IS NULL")]
    [InlineData("not (Note ge null)", "q.\"note\" IS NOT NULL")]
    // gt and lt stay false with any null operand, both null included.
    [InlineData("null gt null", "FALSE")]
    [InlineData("null lt null", "FALSE")]
    [InlineData("not (null lt null)", "TRUE")]
    [InlineData("Note gt null", "FALSE")]
    // One nullable operand: unchanged (only one operand can be null).
    [InlineData("Ratio ge 5", "(q.\"ratio\" IS NOT NULL AND q.\"ratio\" >= $2)")]
    [InlineData("not (Ratio le 5)", "(q.\"ratio\" IS NULL OR q.\"ratio\" > $2)")]
    // Two nullable operands: both null is true for ge/le, and not() is its two-valued complement.
    [InlineData("Ratio ge Score", "((q.\"ratio\" IS NOT NULL AND q.\"score\" IS NOT NULL AND q.\"ratio\" >= q.\"score\") OR (q.\"ratio\" IS NULL AND q.\"score\" IS NULL))")]
    [InlineData("not (Ratio le Score)", "NOT ((q.\"ratio\" IS NOT NULL AND q.\"score\" IS NOT NULL AND q.\"ratio\" <= q.\"score\") OR (q.\"ratio\" IS NULL AND q.\"score\" IS NULL))")]
    [InlineData("Ratio gt Score", "(q.\"ratio\" IS NOT NULL AND q.\"score\" IS NOT NULL AND q.\"ratio\" > q.\"score\")")]
    public void Ge_le_with_null_literals(string filter, string where)
    {
        Where(filter).Should().Be(where);
    }

    [Theory]
    // Two nullable operands: rows where both are null must be kept by ge/le (they are kept by eq).
    [InlineData("Note ge Note")]
    [InlineData("Ratio le Ratio")]
    [InlineData("Ratio ge Score")]
    public void Ge_le_keep_rows_where_both_operands_are_null(string filter)
    {
        var where = Where(filter);
        where.Should().Contain(" IS NULL", "null ge null is true (both operands null), so the rows where both are null must be selected");
    }

    [Fact]
    public void Not_ge_drops_rows_where_both_operands_are_null()
    {
        // not(Note ge Note): Note ge Note is true for every row (non-null: x >= x; null: both null), so nothing is left.
        var where = Where("not (Note ge Note)");
        where.Should().NotContain("q.\"note\" IS NULL OR", "for a null Note, Note ge Note is true and not(true) is false");
    }
}
