using System.Data;
using System.Text;
using FluentAssertions;
using Npgsql;
using OpenAutoMapper.Sql.Composition;
using OpenAutoMapper.Sql.Postgres;
using OpenAutoMapper.Sql.SqlServer;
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
    public void Nested_functions_grow_the_SQL_linearly()
    {
        // 210f450: 10 levels wrote 265,365 characters for SQL Server, 12 levels 1,064,085 (x4 per 2 levels); 20 levels
        // took 12 GiB of memory before SQL Server refused the statement. The nesting limit is now fixed (8 calls; a level
        // here is 2), and each level adds the same text.
        int Size(Sources src, int levels) => Composer.Sql(src.All(Composer.Query<TOrder>(IndexOfBomb(levels)))).Sql.Length;
        foreach (var src in new[] { Sources.SqlServer, Sources.Postgres })
        {
            int one = Size(src, 1), two = Size(src, 2), three = Size(src, 3);
            output.WriteLine($"{src.Dialect.GetType().Name}: 1 level {one} chars, 2 levels {two}, 3 levels {three}");
            (three - two).Should().Be(two - one, "each level adds the same text");
        }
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
        e.Message.Should().StartWith("Function calls are nested more than 8 levels deep");
    }

    [Fact]
    public void Functions_nested_to_the_limit_are_accepted()
    {
        // 3 levels are 7 nested calls; tolower(trim(substring(concat(...)))) and the like stay well within 8.
        Composer.Sql(Sources.SqlServer.All(Composer.Query<TOrder>(IndexOfBomb(3))));
        Composer.Query<TOrder>("$filter=length(tolower(toupper(trim(substring(concat(concat(Name,Note),Name),1,2))))) eq 1");
    }

    // ---------------- F2: one expression budget per request ----------------

    private static string InList(int items, int from = 1) => "Id in (" + string.Join(",", Enumerable.Range(from, items)) + ")";

    public static TheoryData<string> SplitAcrossOptions => new()
    {
        // 19 chained filter(Id in (…97…)) steps passed at 210f450 with 1,881 nodes and 1,845 parameters (SQL Server: 8623).
        "$apply=filter(" + InList(60) + ")/filter(" + InList(60) + ")",
        "$filter=" + InList(60) + "&$expand=Lines($filter=" + InList(60) + ")",
        "$filter=" + InList(60) + "&$expand=Customer($expand=Orders($filter=" + InList(60) + "))",
        "$apply=filter(@c)&$filter=@c&@c=" + InList(60),
        "$select=Id&$expand=Lines($filter=@c),Customer($expand=Orders($filter=@c))&@c=" + InList(60),
    };

    [Theory]
    [MemberData(nameof(SplitAcrossOptions))]
    public void The_node_budget_covers_the_whole_request(string query)
    {
        var e = Assert.Throws<ODataException>(() => Composer.Query<TOrder>(query));
        (e.Status, e.Code).Should().Be((400, "LimitExceeded"));
        e.Message.Should().StartWith("The request's expressions have more than 100 nodes in all (MaxNodeCount covers $filter, $apply, $orderby, $expand and parameter aliases together)");
    }

    [Fact]
    public void The_reviewers_filter_chain_is_a_400()
    {
        // As many filter(Id in (…97…)) steps as fit in 4,096 characters: 19 at 210f450, 1,881 nodes, 1,845 parameters.
        var one = "filter(Id in (" + string.Join(",", Enumerable.Repeat("1", 97)) + "))";
        var parts = new List<string>();
        while (("$apply=" + string.Join("/", parts.Append(one)) + "&$count=true").Length <= 4096)
        {
            parts.Add(one);
        }

        parts.Should().HaveCount(19);
        var e = Assert.Throws<ODataException>(() => Composer.Query<TOrder>("$apply=" + string.Join("/", parts) + "&$count=true"));
        (e.Status, e.Code).Should().Be((400, "LimitExceeded"));
        e.Message.Should().StartWith("The request's expressions have more than 100 nodes in all");
    }

    [Fact]
    public void A_request_within_the_budget_may_spread_it_over_its_options()
    {
        // 32 nodes each (Id, in, 30 items).
        Composer.Sql(Sources.SqlServer.All(Composer.Query<TOrder>("$filter=" + InList(30) + "&$expand=Lines($filter=" + InList(30) + ")")));
        Composer.Query<TOrder>("$apply=filter(" + InList(30) + ")/filter(" + InList(30) + ")/filter(" + InList(30) + ")");
    }

    [Fact]
    public void Any_and_all_are_counted_over_the_whole_request()
    {
        var eleven = string.Join(" or ", Enumerable.Repeat("Lines/any()", 11));
        var e = Assert.Throws<ODataException>(() => Composer.Query<TOrder>("$filter=" + eleven));
        (e.Status, e.Code).Should().Be((400, "LimitExceeded"));
        e.Message.Should().StartWith("The request has more than 10 any/all operators in all (MaxAnyAllCount)");

        var six = string.Join(" or ", Enumerable.Repeat("Lines/any()", 6));
        var five = string.Join(" or ", Enumerable.Repeat("Lines/all(l: l/Qty gt 1)", 5));
        Assert.Throws<ODataException>(() => Composer.Query<TOrder>("$filter=" + six + "&$expand=Customer($expand=Orders($filter=" + five + "))")).Code.Should().Be("LimitExceeded");
        Assert.Throws<ODataException>(() => Composer.Query<TOrder>("$apply=filter(" + six + ")/filter(" + five + ")")).Code.Should().Be("LimitExceeded");
        Composer.Query<TOrder>("$filter=" + string.Join(" or ", Enumerable.Repeat("Lines/any()", 10)));

        // Nesting is still bounded per expression by MaxAnyAllDepth.
        Assert.Throws<ODataException>(() => Composer.Query<TCustomer>("$filter=Orders/any(o: o/Lines/any(l: l/Qty gt 1))", limits: new ODataLimits { MaxAnyAllDepth = 1 }))
            .Message.Should().StartWith("any/all nesting is limited to 1");
    }

    [Fact]
    public void Apply_steps_are_bounded_by_the_node_budget()
    {
        // MaxApplyTransformations is gone: every filter(…) step costs at least one node, the cheapest (a Boolean member)
        // exactly one, so 101 of them pass MaxNodeCount.
        var e = Assert.Throws<ODataException>(() => Composer.Query<TOrder>("$apply=" + string.Join("/", Enumerable.Repeat("filter(Active)", 101))));
        (e.Status, e.Code, e.Target).Should().Be((400, "LimitExceeded", "$apply"));
        e.Message.Should().StartWith("The request's expressions have more than 100 nodes in all");
        Composer.Query<TOrder>("$apply=" + string.Join("/", Enumerable.Repeat("filter(Active)", 99)) + "/groupby((Status))");
    }

    [Fact]
    public void An_in_list_is_bounded_by_the_node_budget()
    {
        // MaxInItems is gone: each item is a node, so the default MaxNodeCount (100) refuses an 'in' list long before 100
        // items could matter; the operand and the operator count too.
        var e = Assert.Throws<ODataException>(() => Composer.Query<TOrder>("$filter=" + InList(100)));
        (e.Status, e.Code, e.Target).Should().Be((400, "LimitExceeded", "$filter"));
        e.Message.Should().StartWith("The request's expressions have more than 100 nodes in all");
        Composer.Query<TOrder>("$filter=" + InList(98));
        Assert.Throws<ODataException>(() => Composer.Query<TOrder>("$filter=" + InList(99))).Code.Should().Be("LimitExceeded");
    }

    [Fact]
    public void A_round_trip_carries_at_most_2000_parameters()
    {
        // SQL Server refuses more than 2,100 parameters per command; the cap is the same on both providers.
        var generous = new ODataLimits { MaxNodeCount = 100_000, MaxQueryLength = 1_000_000 };
        foreach (var src in new[] { Sources.SqlServer, Sources.Postgres })
        {
            var e = Assert.Throws<ODataException>(() => Composer.Sql(src.All(Composer.Query<TOrder>("$select=Id&$filter=" + InList(2_000), limits: generous))));
            (e.Status, e.Code).Should().Be((400, "LimitExceeded"));
            e.Message.Should().Be("The request needs more than 2000 parameters (one per literal, per statement on PostgreSQL); use fewer values.");
            Composer.Sql(src.All(Composer.Query<TOrder>("$select=Id&$filter=" + InList(1_990), limits: generous)));
        }

        // PostgreSQL numbers parameters per statement: the count and the page each carry the list.
        Assert.Throws<ODataException>(() => Composer.Sql(Sources.Postgres.All(Composer.Query<TOrder>("$count=true&$select=Id&$filter=" + InList(1_100), limits: generous))));
        Composer.Sql(Sources.SqlServer.All(Composer.Query<TOrder>("$count=true&$select=Id&$filter=" + InList(1_100), limits: generous)));
    }

    // ---------------- F3: the rows and bytes of one response ----------------

    private static DataTable Orders(int count) =>
        Table.Of(["id"], [typeof(int)], Enumerable.Range(1, count).Select(i => new object?[] { i }).ToArray());

    /// <summary>Lines(Id) of orders 1..<paramref name="orders"/>, <paramref name="perOrder"/> each, numbered per order.</summary>
    private static DataTable Lines(int orders, int perOrder) =>
        Table.Of(["id", "order_id", "oa_rn"], [typeof(int), typeof(int), typeof(long)],
            Enumerable.Range(0, orders * perOrder).Select(i => new object?[] { i, (i / perOrder) + 1, (long)(i % perOrder) + 1 }).ToArray());

    private static async Task<(int Status, string Code, string Message, string Body)> RunAsync(string query, Func<IReadOnlyList<ComposedStatement>, DataTable[]> results, ODataLimits? limits = null)
    {
        var dialect = new CannedDialect(PostgresDialect.Instance, results);
        var src = new Sources(new FakeSession(), dialect);
        var q = src.All(Composer.Query<TOrder>(query, limits: limits), src.Orders());
        try
        {
            using var response = await q.ExecuteAsync(null, CancellationToken.None);
            return (200, "", "", Encoding.UTF8.GetString(response.Body.Span));
        }
        catch (ODataException e)
        {
            return (e.Status, e.Code, e.Message, "");
        }
    }

    [Fact]
    public async Task An_expansion_at_the_defaults_fits_the_response_budget()
    {
        // 100 orders x 100 lines: the page size and the nested $top of the defaults.
        var (status, _, _, body) = await RunAsync("$select=Id&$expand=Lines($select=Id)", _ => [Lines(100, 100), Orders(100)]);
        status.Should().Be(200);
        Occurrences(body, "{\"Id\":").Should().Be(100 + (100 * 100));
    }

    [Fact]
    public async Task Fan_out_beyond_the_row_budget_is_a_400_that_names_the_limit()
    {
        // At 210f450 Customers?$expand=Orders($expand=Lines) could buffer page size x 100 x 100 rows (132 MB of JSON).
        var (status, code, message, _) = await RunAsync("$select=Id&$expand=Lines($select=Id)", _ => [Lines(260, 100), Orders(100)]);
        (status, code).Should().Be((400, "LimitExceeded"));
        message.Should().Be("The response would hold more than 25000 rows, counting expanded ones (MaxResponseRows); narrow the expansion with $top, e.g. $expand=Lines($top=10).");
    }

    [Fact]
    public void Child_statements_return_at_most_the_row_budget_plus_one()
    {
        foreach (var src in new[] { Sources.Postgres, Sources.SqlServer })
        {
            var batch = src.All(Composer.Query<TOrder>("$select=Id&$expand=Lines($select=Id;$expand=Product),Customer")).Compose(100, false);
            var children = batch.Statements.Take(batch.Statements.Count - 1).ToList();
            children.Should().HaveCount(3);
            foreach (var statement in children)
            {
                var tail = src.Dialect is PostgresDialect ? " LIMIT " : " OFFSET 0 ROWS FETCH NEXT ";
                var cap = statement.Sql[(statement.Sql.LastIndexOf(tail, StringComparison.Ordinal) + tail.Length)..].Replace(" ROWS ONLY", "", StringComparison.Ordinal);
                statement.Sql.Should().EndWith(tail + cap + (src.Dialect is PostgresDialect ? "" : " ROWS ONLY"));
                statement.Scope.Describe().Single(p => p.Placeholder == cap).Parameter.Value.Should().Be(SqlValue.Of(25_001L));
            }
        }
    }

    [Fact]
    public async Task The_row_and_byte_budgets_are_configurable()
    {
        var small = new ODataLimits { MaxResponseRows = 150 };
        (await RunAsync("$select=Id&$expand=Lines($select=Id)", _ => [Lines(100, 2), Orders(100)], small)).Code.Should().Be("LimitExceeded");
        (await RunAsync("$select=Id&$expand=Lines($select=Id)", _ => [Lines(25, 2), Orders(100)], small)).Status.Should().Be(200);

        // Bytes: wide rows (here long names) hit MaxResponseBytes whatever the row count.
        var name = new string('x', 10_000);
        var page = Table.Of(["id", "name"], [typeof(int), typeof(string)], Enumerable.Range(1, 100).Select(i => new object?[] { i, name }).ToArray());
        var bytes = new ODataLimits { MaxResponseBytes = 500_000 };
        var (status, code, message, _) = await RunAsync("$select=Id,Name", _ => [page], bytes);
        (status, code).Should().Be((400, "LimitExceeded"));
        message.Should().Be("The response would be larger than 500000 bytes (MaxResponseBytes); ask for less with $top, $select or the options of $expand.");
        (await RunAsync("$select=Id,Name", _ => [page])).Status.Should().Be(200);
    }

    // ---------------- F5: inputs that reached the database as a 500 ----------------

    [Theory]
    [InlineData("substring(Name, 1 add 1) eq 'x'", "substr(q.\"name\", CAST(($2 + $3) AS integer) + 1) = $4")]
    [InlineData("substring(Name, Big) eq 'x'", "substr(q.\"name\", CAST(q.\"big\" AS integer) + 1) = $2")]
    [InlineData("substring(Name, Id add 3000000000, Big) eq 'x'", "substr(q.\"name\", CAST((q.\"id\" + $2) AS integer) + 1, CAST(q.\"big\" AS integer)) = $3")]
    public void PostgreSQL_substring_takes_integer_positions_whatever_the_argument_type(string filter, string fragment)
    {
        // 210f450: substr(character varying, bigint) does not exist (42883), a 500. A value beyond Int32 is now a data
        // error (22003), a 400, as on SQL Server.
        Composer.Sql(Sources.Postgres.All(Composer.Query<TOrder>("$select=Id&$filter=" + filter))).Sql.Should().Contain(fragment);
    }

    [Fact]
    public void SQL_Server_substring_takes_int_positions_too()
    {
        Composer.Sql(Sources.SqlServer.All(Composer.Query<TOrder>("$select=Id&$filter=substring(Name, Id add 3000000000, Big) eq 'x'"))).Sql
            .Should().Contain("SUBSTRING(q.[name], CAST((q.[id] + @p1) AS int) + 1, CAST(q.[big] AS int)) = @p2");
    }

    [Theory]
    [InlineData("Score gt 1e300", 1e300)]
    [InlineData("Score lt 3.5e38", 3.5e38)]
    [InlineData("Score in (1, 1e300)", 1e300)]
    [InlineData("Score add 1e300 gt 0", 1e300)]
    public void A_double_beyond_real_stays_a_double(string filter, double value)
    {
        // 210f450: (float)1e300 is +Infinity, sent as real; SQL Server refused it (8023), a 500.
        foreach (var src in new[] { Sources.SqlServer, Sources.Postgres })
        {
            var (_, ps) = Composer.Sql(src.All(Composer.Query<TOrder>("$select=Id&$filter=" + filter)));
            var p = ps.Single(x => !x.Parameter.IsBaseParameter && x.Parameter.Value.Dbl == value).Parameter;
            p.Value.Kind.Should().Be(ValueKind.Double);
            if (src == Sources.SqlServer)
            {
                p.StoreType.Should().Be("float");
            }
        }

        Composer.Query<TOrder>("$filter=Score gt 1.5").Plan.Filter.Should().BeOfType<Language.CompareExpr>()
            .Which.Right.Should().BeOfType<Language.LiteralExpr>().Which.Value!.Value.Kind.Should().Be(ValueKind.Single);
    }

    [Fact]
    public void SQL_Server_never_sends_a_non_finite_real()
    {
        var scope = SqlServerDialect.Instance.CreateBatchScope();
        scope.Placeholder(new SqlParam(new SqlValue(ValueKind.Single, Dbl: 1e300), "real"));
        var (_, sent) = scope.Describe().Single();
        (sent.Value.Kind, sent.StoreType).Should().Be((ValueKind.Double, "float"));
        ((Microsoft.Data.SqlClient.SqlParameter)scope.Parameters[0]).Value.Should().Be(1e300);
    }

    public static TheoryData<string, string, string> InfinityBoundaries => new()
    {
        { "Created gt 0001-01-01T00:00:00Z", "q.\"created_at\" > CAST($2 AS timestamp with time zone)", "0001-01-01 00:00:00.000000+00" },
        { "Created gt 0001-01-01T05:00:00+05:00", "q.\"created_at\" > CAST($2 AS timestamp with time zone)", "0001-01-01 00:00:00.000000+00" },
        { "year(9999-12-31T23:59:59.9999999Z) eq 9999", "EXTRACT(YEAR FROM ((CAST($2 AS timestamp with time zone)) AT TIME ZONE 'UTC'))", "9999-12-31 23:59:59.999999+00" },
        { "Day eq 0001-01-01", "q.\"day\" = CAST($2 AS date)", "0001-01-01" },
        { "year(9999-12-31) eq 9999", "EXTRACT(YEAR FROM CAST($2 AS date))", "9999-12-31" },
        { "Stamp lt 9999-12-31T23:59:59.9999999Z", "q.\"stamp\" < CAST($2 AS timestamp without time zone)", "9999-12-31 23:59:59.999999" },
    };

    [Theory]
    [MemberData(nameof(InfinityBoundaries))]
    public void PostgreSQL_sends_the_CLR_date_boundaries_as_dates_not_infinity(string filter, string fragment, string text)
    {
        // 210f450: Npgsql sent DateTime/DateTimeOffset/DateOnly MinValue and MaxValue as -infinity/infinity, so
        // year(0001-01-01T00:00:00Z) failed (0A000, a 500) and Day eq 0001-01-01 compared with -infinity.
        var batch = Sources.Postgres.All(Composer.Query<TOrder>("$select=Id&$filter=" + filter)).Compose(10, false);
        var statement = batch.Statements.Single();
        statement.Sql.Should().Contain(fragment);
        statement.Scope.Parameters[1].Should().BeOfType<NpgsqlParameter<string>>().Which.TypedValue.Should().Be(text);
    }

    [Fact]
    public void Other_dates_travel_as_typed_parameters()
    {
        var statement = Sources.Postgres.All(Composer.Query<TOrder>("$select=Id&$filter=Created gt 0001-01-01T00:00:01Z and Day lt 9999-12-30")).Compose(10, false).Statements.Single();
        statement.Sql.Should().Contain("q.\"created_at\" > $2").And.Contain("q.\"day\" < $3");
        statement.Scope.Parameters[1].Should().BeOfType<NpgsqlParameter<DateTimeOffset>>();
        statement.Scope.Parameters[2].Should().BeOfType<NpgsqlParameter<DateOnly>>();
    }

    // ---------------- F6: any/all inside a lambda over the root's collection ----------------

    [Theory]
    [InlineData("$filter=Lines/any(a: Lines/any(b: b/Id add a/Id eq -1))")]
    [InlineData("$filter=Lines/all(a: Lines/any())")]
    [InlineData("$filter=Lines/any(a: a/Qty gt 1 and not Lines/all(b: b/Qty gt a/Qty))")]
    [InlineData("$filter=Lines/any(a: @x)&@x=Lines/any()")]
    public void Any_all_inside_a_lambda_must_start_from_a_lambda_variable(string query)
    {
        // 210f450: Orders?$count=true&$filter=Lines/any(a: Lines/any(b: b/Id add a/Id eq -1)) (78 characters) re-read
        // every line of the tenant for each line: 20 s of database time over 1 million lines.
        var e = Assert.Throws<ODataException>(() => Composer.Query<TOrder>(query));
        (e.Status, e.Code).Should().Be((400, "NotSupported"));
        e.Message.Should().StartWith("any/all over 'Lines' inside a lambda that doesn't start from a lambda variable (write a/…, not Lines/…) is not supported by this service");
    }

    [Fact]
    public void Lambdas_may_still_read_the_outer_row_and_nest_through_their_variable()
    {
        Composer.Sql(Sources.Postgres.All(Composer.Query<TOrder>("$filter=Lines/any(l: l/Qty gt 1 and Total lt 500) and Lines/any()")));
        var customers = Composer.Query<TCustomer>("$filter=Orders/any(o: o/Lines/any(l: l/Qty gt 1) and o/Total gt 5)");
        customers.Plan.Filter.Should().NotBeNull();
    }

    // ---------------- F7: option names compare ASCII-only ----------------

    [Theory]
    [InlineData("$s\u212Aip")]   // KELVIN SIGN lower-cases to 'k'
    [InlineData("$f\u0131lter")]   // dotless i upper-cases to 'I'
    [InlineData("$\u017Fkip")]   // long s upper-cases to 'S'
    [InlineData("$f\u0130lter")]   // dotted capital I
    public void A_non_ASCII_option_name_is_never_a_system_option(string name)
    {
        name = System.Text.RegularExpressions.Regex.Unescape(name);
        var e = Assert.Throws<ODataException>(() => Language.ODataParser.Collect([new(name, "5")]));
        (e.Status, e.Code).Should().Be((400, "UnknownQueryOption"));
        Language.ODataParser.Canonical(name[1..]).Should().BeNull("without '$' it is a custom option, ignored");
        Assert.Throws<ODataException>(() => Composer.Query<TOrder>("$expand=Lines(" + name + "=1)")).Code.Should().Be("UnknownQueryOption");
    }

    [Fact]
    public void Values_named_by_ASCII_words_compare_ASCII_only_too()
    {
        // U+017F (long s) upper-cases to 'S' under OrdinalIgnoreCase.
        Assert.Throws<ODataException>(() => Composer.Query<TOrder>("$count=fal\u017Fe")).Code.Should().Be("InvalidValue");
        Assert.Throws<ODataException>(() => Composer.Query<TOrder>("$format=j\u017Fon")).Code.Should().Be("NotSupported");
        Composer.Query<TOrder>("$count=FALSE&$format=JSON").Plan.Count.Should().BeFalse();
    }

    [Theory]
    [InlineData("$SKIP", "skip")]
    [InlineData("Filter", "filter")]
    [InlineData("$OrderBy", "orderby")]
    public void ASCII_option_names_stay_case_insensitive(string name, string canonical) =>
        Language.ODataParser.Canonical(name).Should().Be(canonical);

    // ---------------- F8: the LIKE escape character ----------------

    [Fact]
    public void LIKE_escapes_with_a_character_no_string_literal_mode_reads_differently()
    {
        // PostgreSQL with standard_conforming_strings=off reads ESCAPE '\' as an unterminated literal.
        var (pg, pgParams) = Composer.Sql(Sources.Postgres.All(Composer.Query<TOrder>("$select=Id&$filter=contains(Name,'5!0%_\\[')")));
        pg.Should().Contain("q.\"name\" LIKE $2 ESCAPE '!'").And.NotContain("\\");
        pgParams[1].Parameter.Value.Str.Should().Be("%5!!0!%!_\\![%");

        var (ms, msParams) = Composer.Sql(Sources.SqlServer.All(Composer.Query<TOrder>("$select=Id&$filter=endswith(Name,'5!0%_\\[')")));
        ms.Should().Contain("q.[name] LIKE @p1 ESCAPE '!'").And.NotContain("\\");
        msParams[1].Parameter.Value.Str.Should().Be("%5!!0!%!_\\![");
    }

    // ---------------- F6/F11: timeouts are a 503 ----------------

    [Fact]
    public void PostgreSQL_classifies_its_timeouts()
    {
        // The shapes Npgsql 10 throws, checked against PostgreSQL 18: a command timeout (also for an NpgsqlBatch),
        // statement_timeout, lock_timeout. A cancelled token throws OperationCanceledException, no DbException.
        var d = PostgresDialect.Instance;
        d.IsTimeout(new NpgsqlException("Exception while reading from stream", new TimeoutException("Timeout during reading attempt"))).Should().BeTrue();
        d.IsTimeout(new PostgresException("canceling statement due to statement timeout", "ERROR", "ERROR", "57014")).Should().BeTrue();
        d.IsTimeout(new PostgresException("canceling statement due to lock timeout", "ERROR", "ERROR", "55P03")).Should().BeTrue();
        d.IsTimeout(new PostgresException("division by zero", "ERROR", "ERROR", "22012")).Should().BeFalse();
        d.IsTimeout(new NpgsqlException("Exception while reading from stream", new IOException())).Should().BeFalse();
    }

    [Fact]
    public async Task No_connection_in_time_is_a_503_and_other_open_failures_stay_the_servers()
    {
        // K3 L1 reverses dc50ca4: a pool or connect timeout is the service being busy (503, Retry-After), not a failure.
        // A command timeout's shape while opening (FakeTimeout) or a refused connection is not that, and stays a 500.
        var dialect = new CannedDialect(PostgresDialect.Instance, _ => [Orders(1)]);
        ODataSqlQuery<TOrder> Query(Exception failure) => Composer.Query<TOrder>("$select=Id").ApplyTo(new Sources(new ClosedSession(failure), dialect).Orders());

        var busy = await Assert.ThrowsAsync<ODataException>(() => Query(new NpgsqlException("The connection pool has been exhausted", new TimeoutException())).ExecuteAsync(null, CancellationToken.None));
        (busy.Status, busy.Code, busy.RetryAfterSeconds).Should().Be((503, "ServiceUnavailable", (int?)1));
        await Assert.ThrowsAsync<FakeTimeout>(() => Query(new FakeTimeout()).ExecuteAsync(null, CancellationToken.None));
        await Assert.ThrowsAsync<NpgsqlException>(() => Query(new NpgsqlException("Failed to connect", new IOException())).ExecuteAsync(null, CancellationToken.None));
        dialect.Executed.Should().BeEmpty();
    }

    [Fact]
    public void SqlClient_runs_out_of_pooled_connections_after_its_connect_timeout()
    {
        // Checked against SQL Server 2022 with Max Pool Size=1: the pool's InvalidOperationException comes after exactly
        // Connect Timeout; a configuration error (also an InvalidOperationException) at once. Its message is localized.
        var d = SqlServerDialect.Instance;
        using var connection = new Microsoft.Data.SqlClient.SqlConnection("Server=x;Connect Timeout=2");
        d.IsOpenTimeout(new InvalidOperationException("Timeout expired."), connection, TimeSpan.FromSeconds(2.01)).Should().BeTrue();
        d.IsOpenTimeout(new InvalidOperationException("Timeout expired."), connection, TimeSpan.FromSeconds(1.95)).Should().BeTrue("the driver's timer may fire a little before ours");
        d.IsOpenTimeout(new InvalidOperationException("The ConnectionString property has not been initialized."), connection, TimeSpan.Zero).Should().BeFalse();
        d.IsOpenTimeout(new IOException(), connection, TimeSpan.FromSeconds(5)).Should().BeFalse();
    }

    // ---------------- Neon review hardening: MaxSkip, MaxExpandCount, NextLink overflow, LIKE fixed char, chunked buffer ----------------

    [Fact]
    public void MaxSkip_is_enforced_at_root_and_inside_expand()
    {
        var root = Assert.Throws<ODataException>(() => Composer.Query<TOrder>("$skip=10001"));
        (root.Status, root.Code, root.Target).Should().Be((400, "LimitExceeded", "$skip"));

        var nested = Assert.Throws<ODataException>(() => Composer.Query<TOrder>("$expand=Lines($skip=10001)"));
        (nested.Status, nested.Code, nested.Target).Should().Be((400, "LimitExceeded", "$expand(Lines)/$skip"));

        Composer.Query<TOrder>("$skip=10000&$expand=Lines($skip=10000)").Plan.Skip.Should().Be(10000);
    }

    [Fact]
    public void MaxExpandCount_caps_total_expansions_across_all_levels()
    {
        var limits = new ODataLimits { MaxExpandCount = 2 };
        // Lines + Product + Customer = 3 expansions across depth 2.
        var ex = Assert.Throws<ODataException>(() => Composer.Query<TOrder>("$expand=Lines($expand=Product),Customer", limits: limits));
        (ex.Status, ex.Code, ex.Target).Should().Be((400, "LimitExceeded", "$expand"));
        ex.Message.Should().Contain("MaxExpandCount");

        // Exactly 2 expansions is accepted.
        Composer.Query<TOrder>("$expand=Lines($expand=Product)", limits: limits).Plan.Expand.Should().ContainSingle();
    }

    [Fact]
    public async Task NextLink_uses_64bit_skip_arithmetic_without_overflow()
    {
        var limits = new ODataLimits { MaxSkip = int.MaxValue, PageSize = 1 };
        var dialect = new CannedDialect(PostgresDialect.Instance, _ => [Orders(2)]);
        var src = new Sources(new FakeSession(), dialect);
        var query = Composer.Query<TOrder>($"$select=Id&$skip={int.MaxValue - 1}&$top=2", limits: limits);
        using var res = await src.All(query).ExecuteAsync(null, CancellationToken.None);
        var json = Encoding.UTF8.GetString(res.Body.Span);
        json.Should().Contain("%24skip=2147483647");

        var queryMax = Composer.Query<TOrder>($"$select=Id&$skip={int.MaxValue}&$top=2", limits: limits);
        using var resMax = await src.All(queryMax).ExecuteAsync(null, CancellationToken.None);
        Encoding.UTF8.GetString(resMax.Body.Span).Should().Contain("%24skip=2147483648");
    }

    [Fact]
    public void LIKE_never_binds_fixed_length_char_nchar_or_bpchar_and_overlong_nchar_widens()
    {
        Sql.SqlSource<TProduct> WithStoreType(ISqlDialect dialect, string storeType) =>
            new(new FakeSession(), dialect, new SqlSourceDescription("Test.FixedChar",
                new SqlTemplate(["SELECT p.id, p.name FROM products p"], []),
                [new SqlSourceColumn("Id", "id", "bigint", false), new SqlSourceColumn("Name", "name", storeType, false)]), []);

        var (_, msParams) = Composer.Sql(Composer.Query<TProduct>("$select=Id&$filter=startswith(Name,'ab')").ApplyTo(WithStoreType(SqlServerDialect.Instance, "nchar(10)")));
        msParams[0].Parameter.StoreType.Should().Be("nvarchar(4000)", "nchar(10) would pad the LIKE pattern and cap at 4000");

        var (_, pgParams) = Composer.Sql(Composer.Query<TProduct>("$select=Id&$filter=endswith(Name,' ')").ApplyTo(WithStoreType(PostgresDialect.Instance, "character(10)")));
        pgParams[0].Parameter.StoreType.Should().BeNull("bpchar strips trailing spaces when cast to text for LIKE");

        // Over-long equality literal (> 4000 chars on nchar, > 8000 on char) widens to nvarchar(4000) -> nvarchar(max) instead of truncating.
        string SentType(string value, string columnType)
        {
            var scope = SqlServerDialect.Instance.CreateBatchScope();
            scope.Placeholder(new SqlParam(SqlValue.Of(value), columnType));
            return scope.Describe().Single().Parameter.StoreType!;
        }

        SentType(new string('a', 4001), "nchar(10)").Should().Be("nvarchar(4000)");
        SentType(new string('a', 8001), "char(10)").Should().Be("nvarchar(4000)");
    }

    [Fact]
    public async Task PooledBufferWriter_writes_multi_chunk_and_enforces_byte_budget_early()
    {
        var budget = new Composition.ResponseBudget(new ODataLimits { MaxResponseBytes = 100_000 });
        using var w = new Json.PooledBufferWriter(1024, budget.Bytes);
        var payload = new byte[70_000];
        Array.Fill(payload, (byte)'x');
        payload.CopyTo(w.GetSpan(payload.Length));
        w.Advance(payload.Length);
        w.TotalBytes.Should().Be(70_000);
        using var ms = new MemoryStream();
        await w.WriteToAsync(ms, CancellationToken.None);
        ms.Length.Should().Be(70_000);
        Assert.Throws<ODataException>(() => w.GetSpan(40_000)).Code.Should().Be("LimitExceeded");
    }
}
