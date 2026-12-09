using FluentAssertions;
using OpenAutoMapper.Sql.Composition;
using Xunit;
using Xunit.Abstractions;

namespace OpenAutoMapper.OData.Tests;

/// <summary>
/// Regression tests for the security review of 1.3.0's OData support: the cost of a request is bounded (composed SQL,
/// expression budgets, response size), and client input yields a 400 that names the reason, never a 500.
/// </summary>
public class HardeningTests(ITestOutputHelper output)
{
    // E(0) = Name; E(k+1) = substring(Name,indexof(E(k),'a')); the filter is indexof(E(k),'a') eq 1, nested 2k+1 calls deep.
    private static string IndexOfBomb(int levels)
    {
        var e = "Name";
        for (var i = 0; i < levels; i++)
        {
            e = "substring(Name,indexof(" + e + ",'a'))";
        }

        return "$select=Id&$filter=indexof(" + e + ",'a') eq 1";
    }

    private static int Occurrences(string s, string what)
    {
        var n = 0;
        for (var i = s.IndexOf(what, StringComparison.Ordinal); i >= 0; i = s.IndexOf(what, i + 1, StringComparison.Ordinal))
        {
            n++;
        }

        return n;
    }

    // ---------------- F1: the SQL Server indexof bomb ----------------

    public static TheoryData<string, ScalarFunction, ValueKind, int> Functions()
    {
        var data = new TheoryData<string, ScalarFunction, ValueKind, int>();
        foreach (var dialect in new[] { "postgres", "sqlserver" })
        {
            foreach (var f in Enum.GetValues<ScalarFunction>())
            {
                var kinds = f switch
                {
                    ScalarFunction.Year or ScalarFunction.Month or ScalarFunction.Day or ScalarFunction.Hour or ScalarFunction.Minute
                        or ScalarFunction.Second or ScalarFunction.Date or ScalarFunction.Time =>
                        new[] { ValueKind.DateTimeOffset, ValueKind.DateTime, ValueKind.DateOnly, ValueKind.TimeOnly },
                    ScalarFunction.Round or ScalarFunction.Floor or ScalarFunction.Ceiling =>
                        new[] { ValueKind.Int32, ValueKind.Int64, ValueKind.Decimal, ValueKind.Double, ValueKind.Single },
                    ScalarFunction.Now => new[] { ValueKind.DateTimeOffset },
                    _ => new[] { ValueKind.String },
                };
                var arities = f switch
                {
                    ScalarFunction.Now => new[] { 0 },
                    ScalarFunction.IndexOf or ScalarFunction.Concat => new[] { 2 },
                    ScalarFunction.Substring => new[] { 2, 3 },
                    _ => new[] { 1 },
                };
                foreach (var kind in kinds)
                {
                    foreach (var arity in arities)
                    {
                        data.Add(dialect, f, kind, arity);
                    }
                }
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Functions))]
    public void Every_dialect_function_writes_each_argument_once(string dialect, ScalarFunction function, ValueKind kind, int arity)
    {
        // A template that repeats an argument doubles the SQL per nesting level.
        var d = dialect == "postgres" ? Sources.Postgres.Dialect : Sources.SqlServer.Dialect;
        var calls = new int[arity];
        var args = new Action<SqlWriter>[arity];
        for (var i = 0; i < arity; i++)
        {
            var index = i;
            args[i] = w =>
            {
                calls[index]++;
                w.Append("ARG").Append(index.ToString(System.Globalization.CultureInfo.InvariantCulture));
            };
        }

        var writer = new SqlWriter(d, d.CreateBatchScope());
        d.AppendFunction(writer, function, kind, args);
        calls.Should().OnlyContain(c => c == 1, $"{dialect} {function}({kind}) wrote {writer}");
    }

    [Fact]
    public void Nested_indexof_on_SQL_Server_composes_SQL_linear_in_the_nesting()
    {
        // At 210f450, 3 levels (7 nested calls, the deepest the limits accept now) wrote 16 CASE expressions; 10 levels
        // wrote 265 KB of SQL and 2,047 CASE expressions, which SQL Server refused (error 125) with a 500.
        var (sql, _) = Composer.Sql(Sources.SqlServer.All(Composer.Query<TOrder>(IndexOfBomb(3))));
        Occurrences(sql, "CHARINDEX").Should().Be(4, "one CHARINDEX per indexof call (the page is the only statement)");
        Occurrences(sql, "CASE").Should().Be(0);
        sql.Length.Should().BeLessThan(3_000);
    }

    [Fact]
    public void With_the_nesting_limit_raised_the_SQL_still_grows_linearly()
    {
        // 210f450: 10 levels wrote 265,365 characters for SQL Server, 12 levels 1,064,085 (x4 per 2 levels); 20 levels
        // took 12 GiB of memory before SQL Server refused the statement.
        var limits = new ODataLimits { MaxFunctionDepth = 64, MaxNodeCount = 1_000 };
        int Size(Sources src, int levels) => Composer.Sql(src.All(Composer.Query<TOrder>(IndexOfBomb(levels), limits: limits))).Sql.Length;
        int ms10 = Size(Sources.SqlServer, 10), ms20 = Size(Sources.SqlServer, 20), pg10 = Size(Sources.Postgres, 10), pg20 = Size(Sources.Postgres, 20);
        output.WriteLine($"SQL Server: 10 levels {ms10} chars, 20 levels {ms20} chars; PostgreSQL: 10 levels {pg10}, 20 levels {pg20}");
        ms20.Should().BeLessThan(2 * ms10 + 500, "each level adds the same text");
        ms20.Should().BeLessThan(10_000);
        pg20.Should().BeLessThan(2 * pg10 + 500);
    }

    [Fact]
    public void Composed_SQL_is_capped_with_a_400_that_names_the_limit()
    {
        var q = Composer.Query<TOrder>("$select=Id&$count=true&$filter=Name ne 'x'&$expand=Lines($filter=Qty gt 1;$expand=Product)", limits: new ODataLimits { MaxSqlLength = 1_500 });
        var e = Assert.Throws<ODataException>(() => Composer.Sql(Sources.SqlServer.All(q)));
        (e.Status, e.Code).Should().Be((400, "LimitExceeded"));
        e.Message.Should().Be("The request needs more than 1500 characters of SQL (MaxSqlLength); simplify $filter, $apply or $expand.");

        // The default leaves room: the largest request of the default limits' kind composes to a few KB.
        var (sql, _) = Composer.Sql(Sources.SqlServer.All(Composer.Query<TOrder>(
            "$count=true&$filter=Lines/any(l: l/Qty gt 5) and contains(Name,'a') and year(Created) eq 2026&$expand=Lines($filter=Qty gt 3;$orderby=Qty desc;$top=2;$skip=1;$count=true;$expand=Product($select=Name)),Customer($select=Name)")));
        sql.Length.Should().BeLessThan(ODataLimits.Default.MaxSqlLength / 20);
    }

    [Fact]
    public void Composition_stops_when_the_request_is_cancelled()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var query = Sources.Postgres.All(Composer.Query<TOrder>("$select=Id&$count=true"));
        Assert.Throws<OperationCanceledException>(() => query.Compose(10, false, cts.Token));
    }

    [Theory]
    [InlineData(4)]
    [InlineData(10)]
    [InlineData(20)]
    public void Functions_nested_deeper_than_the_limit_are_a_400(int levels)
    {
        var e = Assert.Throws<ODataException>(() => Composer.Query<TOrder>(IndexOfBomb(levels)));
        (e.Status, e.Code).Should().Be((400, "LimitExceeded"));
        e.Message.Should().StartWith("Function calls are nested more than 8 levels deep (MaxFunctionDepth)");
    }

    [Fact]
    public void Functions_nested_to_the_limit_are_accepted()
    {
        // 3 levels are 7 nested calls; tolower(trim(substring(concat(...)))) and the like stay well within 8.
        Composer.Sql(Sources.SqlServer.All(Composer.Query<TOrder>(IndexOfBomb(3))));
        Composer.Query<TOrder>("$filter=length(tolower(toupper(trim(substring(concat(concat(Name,Note),Name),1,2))))) eq 1");
    }
}
