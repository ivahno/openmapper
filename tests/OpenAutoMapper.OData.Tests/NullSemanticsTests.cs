using FluentAssertions;
using Xunit;

namespace OpenAutoMapper.OData.Tests;

/// <summary>
/// ADR 0004 D7, lowered into explicit IS NULL guards: eq/ne treat null as a value; gt/ge/lt/le with null are false;
/// and/or/not are three-valued; a function (or arithmetic) of null is null; $filter keeps only true rows.
/// </summary>
public class NullSemanticsTests
{
    private static string Where(string filter)
    {
        var sql = Composer.Sql(Composer.Query<TOrder>("$select=Id&$filter=" + filter).ApplyTo(Sources.Postgres.Orders())
            .Expand(o => o.Lines, Sources.Postgres.Lines(), o => o.Id, l => l.OrderId)).Sql;
        var start = sql.IndexOf(") AS q WHERE ", StringComparison.Ordinal) + ") AS q WHERE ".Length;
        return sql[start..sql.IndexOf(" ORDER BY", StringComparison.Ordinal)];
    }

    [Theory]
    // ne on a nullable member includes null rows; eq excludes them.
    [InlineData("Note ne 'x'", "(q.\"note\" IS NULL OR q.\"note\" <> $2)")]
    [InlineData("Note eq 'x'", "(q.\"note\" IS NOT NULL AND q.\"note\" = $2)")]
    [InlineData("not (Note eq 'x')", "(q.\"note\" IS NULL OR q.\"note\" <> $2)")]
    // Comparisons with the null literal.
    [InlineData("Note eq null", "q.\"note\" IS NULL")]
    [InlineData("Note ne null", "q.\"note\" IS NOT NULL")]
    [InlineData("null eq null", "TRUE")]
    [InlineData("Total gt null", "FALSE")]
    [InlineData("not (Total gt null)", "TRUE")]
    // gt with a null operand is false, so not(gt) keeps the null rows.
    [InlineData("Ratio gt 5", "(q.\"ratio\" IS NOT NULL AND q.\"ratio\" > $2)")]
    [InlineData("not (Ratio gt 5)", "(q.\"ratio\" IS NULL OR q.\"ratio\" <= $2)")]
    // contains on null is null, and not(null) is null: null rows are excluded both ways.
    [InlineData("contains(Note,'x')", "(q.\"note\" IS NOT NULL AND q.\"note\" LIKE $2 ESCAPE '\\')")]
    [InlineData("not contains(Note,'x')", "(q.\"note\" IS NOT NULL AND q.\"note\" NOT LIKE $2 ESCAPE '\\')")]
    [InlineData("contains(Note,null)", "FALSE")]
    [InlineData("not contains(Note,null)", "FALSE")]
    // A function of a nullable value is null when it is: guarded as a whole; ne still includes it.
    [InlineData("length(Note) eq 3", "(char_length(q.\"note\") IS NOT NULL AND char_length(q.\"note\") = $2)")]
    [InlineData("length(Note) ne 3", "(char_length(q.\"note\") IS NULL OR char_length(q.\"note\") <> $2)")]
    [InlineData("length(null) eq 3", "FALSE")]
    // Arithmetic with a nullable operand.
    [InlineData("Ratio add 1 gt 2", "((q.\"ratio\" + $2) IS NOT NULL AND (q.\"ratio\" + $2) > $3)")]
    [InlineData("Total add null eq null", "TRUE")]
    // Two nullable operands: eq is true when both are null.
    [InlineData("Note eq Name", "(q.\"note\" IS NOT NULL AND q.\"note\" = q.\"name\")")]
    [InlineData("Note eq tolower(Note)", "((q.\"note\" IS NOT NULL AND lower(q.\"note\") IS NOT NULL AND q.\"note\" = lower(q.\"note\")) OR (q.\"note\" IS NULL AND lower(q.\"note\") IS NULL))")]
    // A Boolean member as a condition is null when it is null: not() excludes those rows too.
    [InlineData("Active", "(q.\"active\" IS NOT NULL AND q.\"active\" = $2)")]
    [InlineData("not Active", "(q.\"active\" IS NOT NULL AND q.\"active\" = $2)")]
    [InlineData("Active ne true", "(q.\"active\" IS NULL OR q.\"active\" <> $2)")]
    // has is null for a null target (unlike eq/ne).
    [InlineData("not (Flags has 'Gift')", "(q.\"flags\" & $2) <> $2")]
    // in with null among the items.
    [InlineData("Note in ('a',null)", "((q.\"note\" IS NOT NULL AND q.\"note\" IN ($2)) OR q.\"note\" IS NULL)")]
    [InlineData("not (Note in ('a'))", "(q.\"note\" IS NULL OR q.\"note\" NOT IN ($2))")]
    // Three-valued logic: or with a null side is still true when the other side is.
    [InlineData("Ratio gt 1 or Total gt 2", "((q.\"ratio\" IS NOT NULL AND q.\"ratio\" > $2) OR q.\"total\" > $3)")]
    [InlineData("not (Ratio gt 1 or Total gt 2)", "((q.\"ratio\" IS NULL OR q.\"ratio\" <= $2) AND q.\"total\" <= $3)")]
    // all is NOT EXISTS of a child for which the predicate isn't true.
    [InlineData("Lines/all(l: l/Qty gt 2)", "NOT EXISTS (SELECT 1 FROM (\nSELECT l.id, l.order_id, l.qty, l.product_id FROM lines l WHERE l.tenant_id = $2\n) AS l1 WHERE l1.\"order_id\" = q.\"id\" AND NOT (l1.\"qty\" > $3))")]
    public void Filters_lower_into_two_valued_predicates(string filter, string where)
    {
        Where(filter).Should().Be(where);
    }
}
