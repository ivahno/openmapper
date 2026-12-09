using FluentAssertions;
using OpenAutoMapper.Sql;
using OpenAutoMapper.Sql.Composition;
using Xunit;

namespace OpenAutoMapper.OData.Tests;

/// <summary>The SQL the composer writes for both dialects (ADR 0004 D3): identifiers from metadata, values as parameters.</summary>
public class ComposedSqlTests
{
    private const string PgBase = "SELECT o.id, o.name, o.total, o.status, o.flags, o.note, o.created_at, o.day, o.at_time, o.ratio, o.score, o.uid, o.active, o.stamp, o.small, o.big, o.customer_id FROM orders o WHERE o.tenant_id = ";
    private const string MsBase = "SELECT o.id, o.name, o.total, o.status, o.flags, o.note, o.created_at, o.day, o.at_time, o.ratio, o.score, o.uid, o.active, o.stamp, o.small, o.big, o.customer_id FROM dbo.orders o WHERE o.tenant_id = ";

    private static (string Sql, List<(string Placeholder, SqlParam Parameter)> Parameters) Sql(Sources src, string query, SqlSource<TOrder>? orders = null) =>
        Composer.Sql(src.All(Composer.Query<TOrder>(query), orders));

    private static string Described(List<(string Placeholder, SqlParam Parameter)> ps) =>
        string.Join(", ", ps.Select(p => p.Placeholder + "=" + (p.Parameter.IsBaseParameter ? "base" : p.Parameter.Value + (p.Parameter.StoreType is null ? "" : " " + p.Parameter.StoreType))));

    [Fact]
    public void Count_and_page_on_PostgreSQL()
    {
        var (sql, ps) = Sql(Sources.Postgres, "$filter=Note ne 'x'&$select=Id&$top=5&$count=true");
        sql.Should().Be(
            "SELECT COUNT(*) FROM (\n" + PgBase + "$1\n) AS q WHERE (q.\"note\" IS NULL OR q.\"note\" <> $2);\n" +
            "SELECT q.\"id\" FROM (\n" + PgBase + "$1\n) AS q WHERE (q.\"note\" IS NULL OR q.\"note\" <> $2) ORDER BY q.\"id\" LIMIT $3");
        Described(ps).Should().Be("$1=base, $2='x' character varying, $3=5");
    }

    [Fact]
    public void Count_and_page_on_SQL_Server_share_named_parameters()
    {
        var (sql, ps) = Sql(Sources.SqlServer, "$filter=Note ne 'x'&$select=Id&$top=5&$skip=10&$count=true");
        sql.Should().Be(
            "SELECT COUNT_BIG(*) FROM (\n" + MsBase + "@tenantId\n) AS q WHERE (q.[note] IS NULL OR q.[note] <> @p1);\n" +
            "SELECT q.[id] FROM (\n" + MsBase + "@tenantId\n) AS q WHERE (q.[note] IS NULL OR q.[note] <> @p1) ORDER BY q.[id] OFFSET @p2 ROWS FETCH NEXT @p3 ROWS ONLY");
        Described(ps).Should().Be("@tenantId=base, @p1='x' nvarchar(200), @p2=10 int, @p3=5 int");
    }

    [Fact]
    public void Paging_asks_for_one_row_more_than_the_page_when_more_may_follow()
    {
        var (sql, ps) = Composer.Sql(Sources.Postgres.All(Composer.Query<TOrder>("$select=Id")), pageSize: 7);
        sql.Should().EndWith("ORDER BY q.\"id\" LIMIT $2");
        ps.Single(p => p.Placeholder == "$2").Parameter.Value.Should().Be(SqlValue.Of(8));
    }

    [Fact]
    public void Expansions_run_children_first_restricted_to_the_parent_page()
    {
        var (sql, _) = Sql(Sources.Postgres, "$select=Id&$expand=Lines($filter=Qty gt 1;$orderby=Qty desc;$top=2;$skip=1;$count=true;$select=Id;$expand=Product($select=Name)),Customer($select=Name)&$top=3");
        var statements = sql.Split(";\n");
        statements.Should().HaveCount(4);

        // Nested first: products of the lines on the page of lines of the page of orders.
        statements[0].Should().StartWith("SELECT c2.\"name\", c2.\"id\" FROM (\nSELECT p.id, p.name FROM products p\n) AS c2 WHERE c2.\"id\" IN (SELECT c1p.\"product_id\" FROM (SELECT c1.\"product_id\", c1.\"order_id\", ROW_NUMBER() OVER (PARTITION BY c1.\"order_id\" ORDER BY c1.\"qty\" DESC, c1.\"id\") AS \"oa_rn\"");
        statements[0].Should().EndWith("AS c1p WHERE c1p.\"oa_rn\" > $5 AND c1p.\"oa_rn\" <= $6) LIMIT $7");

        // The lines: numbered per order, with the per-order count, and the first row kept to carry it.
        statements[1].Should().StartWith("SELECT c1p.\"id\", c1p.\"order_id\", c1p.\"product_id\", c1p.\"oa_rn\", c1p.\"oa_cnt\" FROM (SELECT c1.\"id\", c1.\"order_id\", c1.\"product_id\", ROW_NUMBER() OVER (PARTITION BY c1.\"order_id\" ORDER BY c1.\"qty\" DESC, c1.\"id\") AS \"oa_rn\", COUNT(*) OVER (PARTITION BY c1.\"order_id\") AS \"oa_cnt\" FROM (\nSELECT l.id, l.order_id, l.qty, l.product_id FROM lines l WHERE l.tenant_id = $2\n) AS c1 WHERE c1.\"order_id\" IN (SELECT q.\"id\" FROM (\n" + PgBase + "$1\n) AS q ORDER BY q.\"id\" LIMIT $3) AND c1.\"qty\" > $4)");
        statements[1].Should().EndWith("WHERE (c1p.\"oa_rn\" > $5 AND c1p.\"oa_rn\" <= $6 OR c1p.\"oa_rn\" = 1) ORDER BY c1p.\"order_id\", c1p.\"oa_rn\" LIMIT $7");

        // The single-valued customer: no numbering, keyed by the order's customer_id.
        statements[2].Should().Be("SELECT c3.\"name\", c3.\"id\" FROM (\nSELECT c.id, c.name FROM customers c WHERE c.tenant_id = $2\n) AS c3 WHERE c3.\"id\" IN (SELECT q.\"customer_id\" FROM (\n" + PgBase + "$1\n) AS q ORDER BY q.\"id\" LIMIT $3) LIMIT $4");

        // The page selects every expansion's parent key besides $select.
        statements[3].Should().Be("SELECT q.\"id\", q.\"customer_id\" FROM (\n" + PgBase + "$1\n) AS q ORDER BY q.\"id\" LIMIT $2");
    }

    [Fact]
    public void A_second_source_with_the_same_parameter_name_gets_its_own_name_on_SQL_Server()
    {
        var (sql, ps) = Sql(Sources.SqlServer, "$select=Id&$expand=Lines($select=Id),Customer($select=Name)");
        sql.Should().Contain("WHERE l.tenant_id = @tenantId2").And.Contain("WHERE c.tenant_id = @tenantId3");
        ps.Where(p => p.Parameter.IsBaseParameter).Select(p => p.Placeholder).Should().Equal("@tenantId", "@tenantId2", "@tenantId3");
    }

    [Fact]
    public void Any_and_all_become_correlated_exists_over_the_child_source()
    {
        var (sql, _) = Sql(Sources.SqlServer, "$filter=Lines/any(l: l/Qty gt 2) and not Lines/all(l: l/Qty gt 3) and Lines/any()&$select=Id");
        sql.Should().Contain("WHERE (EXISTS (SELECT 1 FROM (\nSELECT l.id, l.order_id, l.qty, l.product_id FROM dbo.lines l WHERE l.tenant_id = @tenantId2\n) AS l1 WHERE l1.[order_id] = q.[id] AND l1.[qty] > @p1)");
        sql.Should().Contain("AS l1 WHERE l1.[order_id] = q.[id] AND NOT (l1.[qty] > @p2))");
        sql.Should().Contain("AS l1 WHERE l1.[order_id] = q.[id])");
    }

    [Fact]
    public void Apply_groups_with_server_generated_aliases_and_provider_neutral_kinds()
    {
        var pg = Sql(Sources.Postgres, "$apply=filter(Total gt 1)/groupby((Status),aggregate(Total with sum as S,Small with average as A,Big with sum as B,Score with average as R,$count as C))&$filter=C gt 1&$orderby=S desc").Sql;
        pg.Should().StartWith("SELECT q.\"g0\", q.\"a0\", q.\"a1\", q.\"a2\", q.\"a3\", q.\"a4\" FROM (SELECT b.\"status\" AS \"g0\", SUM(b.\"total\") AS \"a0\", AVG(CAST(b.\"small\" AS double precision)) AS \"a1\", CAST(SUM(b.\"big\") AS bigint) AS \"a2\", CAST(AVG(b.\"score\") AS real) AS \"a3\", COUNT(*) AS \"a4\" FROM (\n");
        pg.Should().EndWith("AS b WHERE b.\"total\" > $2 GROUP BY b.\"status\") AS q WHERE q.\"a4\" > $3 ORDER BY q.\"a0\" DESC NULLS LAST, q.\"g0\" LIMIT $4");
        var ms = Sql(Sources.SqlServer, "$apply=groupby((Status),aggregate(Small with sum as S,Small with average as A,Score with sum as R,Name with countdistinct as D,$count as C))").Sql;
        ms.Should().Contain("SUM(CAST(b.[small] AS bigint)) AS [a0], AVG(CAST(b.[small] AS float)) AS [a1], CAST(SUM(b.[score]) AS real) AS [a2], COUNT_BIG(DISTINCT b.[name]) AS [a3], COUNT_BIG(*) AS [a4]");
    }

    [Theory]
    [InlineData("postgres", "length(Name) eq 3", "char_length(q.\"name\") = $2")]
    [InlineData("postgres", "indexof(Name,'a') eq 0", "(strpos(q.\"name\", $2) - 1) = $3")]
    [InlineData("postgres", "substring(Name,1) eq 'b'", "substr(q.\"name\", CAST($2 AS integer) + 1) = $3")]
    [InlineData("postgres", "substring(Name,1,2) eq 'b'", "substr(q.\"name\", CAST($2 AS integer) + 1, CAST($3 AS integer)) = $4")]
    [InlineData("postgres", "concat(Name,'c') eq 'd'", "(q.\"name\" || $2) = $3")]
    [InlineData("postgres", "trim(Name) eq 'e'", "btrim(q.\"name\") = $2")]
    [InlineData("postgres", "year(Created) eq 2026", "CAST(EXTRACT(YEAR FROM ((q.\"created_at\") AT TIME ZONE 'UTC')) AS integer) = $2")]
    [InlineData("postgres", "month(Stamp) eq 1", "CAST(EXTRACT(MONTH FROM q.\"stamp\") AS integer) IS NOT NULL AND CAST(EXTRACT(MONTH FROM q.\"stamp\") AS integer) = $2")]
    [InlineData("postgres", "second(Created) eq 1", "CAST(FLOOR(EXTRACT(SECOND FROM ((q.\"created_at\") AT TIME ZONE 'UTC'))) AS integer) = $2")]
    [InlineData("postgres", "date(Created) eq 2026-01-01", "CAST(((q.\"created_at\") AT TIME ZONE 'UTC') AS date) = $2")]
    [InlineData("postgres", "time(Created) lt 10:00:00", "CAST(((q.\"created_at\") AT TIME ZONE 'UTC') AS time) < $2")]
    [InlineData("postgres", "Created lt now()", "q.\"created_at\" < now()")]
    [InlineData("postgres", "round(Total) eq 1", "round(q.\"total\") = $2")]
    [InlineData("postgres", "round(Ratio) eq 1", "CAST(round(CAST(q.\"ratio\" AS numeric)) AS double precision) = $2")]
    [InlineData("postgres", "floor(Total) eq 1 and ceiling(Id) eq 1", "floor(q.\"total\") = $2 AND (q.\"id\") = $3")]
    [InlineData("postgres", "Flags has 'Gift'", "(q.\"flags\" & $2) = $2")]
    [InlineData("postgres", "Id add 1 mul 2 gt -Total", "(q.\"id\" + ($2 * $3)) > (-q.\"total\")")]
    [InlineData("postgres", "Id mod 2 eq 1 and Total div 2 gt 1", "(q.\"id\" % $2) = $3 AND (q.\"total\" / $4) > $5")]
    [InlineData("sqlserver", "length(Name) eq 3", "(DATALENGTH(CAST(q.[name] AS nvarchar(max))) / 2) = @p1")]
    [InlineData("sqlserver", "indexof(Name,'a') eq 0", "(SELECT CHARINDEX(oa_f.n, oa_f.h) - SIGN(DATALENGTH(oa_f.n)) FROM (SELECT q.[name] AS h, @p1 AS n) AS oa_f) = @p2")]
    [InlineData("sqlserver", "substring(Name,1) eq 'b'", "SUBSTRING(q.[name], CAST(@p1 AS int) + 1, 2147483647) = @p2")]
    [InlineData("sqlserver", "concat(Name,'c') eq 'd'", "(CAST(q.[name] AS nvarchar(max)) + @p1) = @p2")]
    [InlineData("sqlserver", "trim(Name) eq 'e'", "LTRIM(RTRIM(q.[name])) = @p1")]
    [InlineData("sqlserver", "year(Created) eq 2026", "DATEPART(year, SWITCHOFFSET(q.[created_at], '+00:00')) = @p1")]
    [InlineData("sqlserver", "hour(At) eq 1", "DATEPART(hour, q.[at_time]) IS NOT NULL AND DATEPART(hour, q.[at_time]) = @p1")]
    [InlineData("sqlserver", "date(Created) eq 2026-01-01", "CAST(SWITCHOFFSET(q.[created_at], '+00:00') AS date) = @p1")]
    [InlineData("sqlserver", "Created lt now()", "q.[created_at] < SYSDATETIMEOFFSET()")]
    [InlineData("sqlserver", "round(Ratio) eq 1", "ROUND(q.[ratio], 0) = @p1")]
    [InlineData("sqlserver", "ceiling(Total) eq 1", "CEILING(q.[total]) = @p1")]
    [InlineData("sqlserver", "Flags has 'Gift'", "(q.[flags] & @p1) = @p1")]
    public void Functions_and_arithmetic_per_dialect(string dialect, string filter, string fragment)
    {
        var src = dialect == "postgres" ? Sources.Postgres : Sources.SqlServer;
        Sql(src, "$select=Id&$filter=" + filter).Sql.Should().Contain(fragment);
    }

    [Fact]
    public void Like_patterns_are_escaped_parameters()
    {
        var pg = Sql(Sources.Postgres, "$filter=contains(Name,'50%_\\') and startswith(Note,'a') and endswith(Name,'[z')&$select=Id");
        pg.Sql.Should().Contain("q.\"name\" LIKE $2 ESCAPE '!'").And.Contain("q.\"note\" LIKE $3 ESCAPE '!'").And.Contain("q.\"name\" LIKE $4 ESCAPE '!'");
        pg.Parameters.Select(p => p.Parameter.Value.Str).Should().Contain(["%50!%!_\\%", "a%", "%[z"]);
        var ms = Sql(Sources.SqlServer, "$filter=endswith(Name,'[z')&$select=Id");
        ms.Parameters.Single(p => !p.Parameter.IsBaseParameter && p.Parameter.Value.Kind == ValueKind.String).Parameter.Value.Str.Should().Be("%![z");
    }

    [Fact]
    public void Enums_are_compared_by_name_or_number_as_the_column_stores_them()
    {
        Sql(Sources.Postgres, "$filter=Status eq 'Shipped'&$select=Id").Parameters.Single(p => p.Placeholder == "$2").Parameter.Value.Should().Be(SqlValue.Of(2));
        var text = Sql(Sources.Postgres, "$filter=Status in ('Paid','Shipped')&$select=Id", Sources.Postgres.Orders(textStatus: true));
        text.Parameters.Where(p => p.Parameter.Value.Kind == ValueKind.String).Select(p => p.Parameter.Value.Str).Should().Equal("Paid", "Shipped");
        text.Parameters[1].Parameter.StoreType.Should().Be("character varying");

        // An ordering comparison and `has` need numbers.
        Sql(Sources.Postgres, "$filter=Status gt 'Paid'&$select=Id").Sql.Should().Contain("q.\"status\" > $2");
        Assert.Throws<ODataException>(() => Sql(Sources.Postgres, "$filter=Status gt 'Paid'", Sources.Postgres.Orders(textStatus: true))).Message
            .Should().Be("Ordering comparison on enum 'Status', which is stored as text is not supported by this service.");
        Assert.Throws<ODataException>(() => Sql(Sources.SqlServer, "$filter=Status eq 'Paid' or Status has 'Paid'", Sources.SqlServer.Orders(textStatus: true))).Code.Should().Be("NotSupported");

        // A column of unknown type counts as a number (the C# member's kind).
        Sql(Sources.SqlServer, "$filter=Status eq 'Paid'&$select=Id", Sources.SqlServer.Orders(unknownTypes: true)).Parameters[1].Parameter.Value.Should().Be(SqlValue.Of(1));
    }

    [Fact]
    public void Columns_described_as_nullable_get_null_guards_even_when_the_member_is_not()
    {
        // SQL Server describes columns read through a CTE or an expression as nullable with an unknown type.
        var described = Sql(Sources.SqlServer, "$filter=Total ne 5&$orderby=Name&$select=Id", Sources.SqlServer.Orders(unknownTypes: true));
        described.Sql.Should().Contain("WHERE (q.[total] IS NULL OR q.[total] <> @p1)");
        described.Parameters[1].Parameter.StoreType.Should().Be("decimal(38,0)");   // typed from the value, no column type to use
        Sql(Sources.SqlServer, "$filter=Total ne 5&$select=Id").Sql.Should().Contain("WHERE q.[total] <> @p1");
        Sql(Sources.Postgres, "$orderby=Name&$select=Id", Sources.Postgres.Orders(unknownTypes: true)).Sql.Should().Contain("ORDER BY q.\"name\" NULLS FIRST, q.\"id\" NULLS FIRST");
    }

    [Fact]
    public void A_hoisted_WITH_starts_each_statement_that_uses_the_base()
    {
        var orders = Sources.SqlServer.Orders(withCte: true);
        var (sql, ps) = Sql(Sources.SqlServer, "$filter=Total gt 1&$select=Id&$count=true&$expand=Lines($select=Id)", orders);
        var statements = sql.Split(";\n");
        statements.Should().HaveCount(3).And.OnlyContain(s => s.StartsWith("WITH recent AS (SELECT * FROM dbo.orders WHERE tenant_id = @tenantId)\n", StringComparison.Ordinal));
        statements[2].Should().Contain("FROM (\nSELECT o.id, o.name, o.total, o.status, o.flags, o.note, o.created_at, o.day, o.at_time, o.ratio, o.score, o.uid, o.active, o.stamp, o.small, o.big, o.customer_id FROM recent o\n) AS q");
        ps.Count(p => p.Parameter.IsBaseParameter).Should().Be(2);   // the orders' tenant (shared by WITH and body) and the lines'
    }

    [Fact]
    public void Two_different_hoisted_WITH_lists_in_one_statement_are_refused_clearly()
    {
        var q = Composer.Query<TOrder>("$expand=Lines");
        var query = q.ApplyTo(Sources.SqlServer.Orders(withCte: true)).Expand(o => o.Lines, Sources.SqlServer.Lines(withCte: true), o => o.Id, l => l.OrderId);
        var e = Assert.Throws<ODataException>(() => Composer.Sql(query));
        e.Status.Should().Be(501);

        // The client learns nothing about the base queries; the server's log gets the details (the inner exception).
        e.Message.Should().Be("This endpoint can't compose this request; the service's log has the details.").And.NotContain("Test.Data");
        e.InnerException!.Message.Should().ContainAll("Test.Data.Orders", "Test.Data.Lines").And.EndWith(
            " both start with WITH (common table expressions), and one statement can hold one hoisted WITH list; this request needs both. Write one of the base queries without WITH.");

        // Without the expansion, the same sources compose.
        Composer.Sql(Composer.Query<TOrder>("$select=Id").ApplyTo(Sources.SqlServer.Orders(withCte: true)));
    }

    [Fact]
    public void Lookup_by_key_adds_the_key_comparison()
    {
        var (sql, ps) = Composer.Sql(Sources.Postgres.All(Composer.Query<TOrder>("$select=Id", Language.ODataRequestKind.Entity, "5")));
        sql.Should().EndWith("WHERE q.\"id\" = $2 ORDER BY q.\"id\" LIMIT $3");
        ps[1].Parameter.Value.Should().Be(SqlValue.Of(5));
        ps[2].Parameter.Value.Should().Be(SqlValue.Of(1));
    }

    [Fact]
    public void A_navigation_without_a_declared_source_is_a_501()
    {
        var q = Composer.Query<TOrder>("$expand=Customer");
        var e = Assert.Throws<ODataException>(() => Composer.Sql(q.ApplyTo(Sources.Postgres.Orders())));
        (e.Status, e.Message).Should().Be((501, "Navigation 'Customer' has no child source on this endpoint."));
    }

    [Fact]
    public void Expand_declarations_are_checked_when_made()
    {
        var q = Composer.Query<TOrder>("").ApplyTo(Sources.Postgres.Orders());
        Assert.Throws<InvalidOperationException>(() => q.Expand(o => o.Lines, Sources.Postgres.Lines(), o => o.Name, l => l.OrderId))
            .Message.Should().Contain("must both be integers, strings or GUIDs");
        Assert.Throws<InvalidOperationException>(() => q.Expand(o => o.Lines, Sources.SqlServer.Lines(), o => o.Id, l => l.OrderId))
            .Message.Should().Contain("must use the same session");
        Assert.Throws<InvalidOperationException>(() => q.Expand(o => o.Lines, Sources.Postgres.Lines(), o => o.Id + 1, l => l.OrderId))
            .Message.Should().Contain("Expected a member of the lambda's parameter");
    }

    [Fact]
    public void Base_parameters_come_first_and_are_created_fresh_for_each_PostgreSQL_statement()
    {
        var batch = Sources.Postgres.All(Composer.Query<TOrder>("$count=true&$select=Id")).Compose(10, false);
        batch.Statements.Should().HaveCount(2);
        var first = batch.Statements[0].Scope.Parameters[0];
        var second = batch.Statements[1].Scope.Parameters[0];
        first.Should().NotBeSameAs(second);
        first.ParameterName.Should().BeEmpty();   // positional
        var ms = Sources.SqlServer.All(Composer.Query<TOrder>("$count=true&$select=Id")).Compose(10, false);
        ms.BatchScope.Parameters[0].ParameterName.Should().Be("@tenantId");
    }
}
