using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using VerifyXunit;
using Xunit;
using static OpenAutoMapper.Sql.Postgres.Generator.Tests.GeneratorHarness;

namespace OpenAutoMapper.Sql.Postgres.Generator.Tests;

/// <summary>[Sql] methods returning SqlSource&lt;T&gt; (ADR 0004 D3): the base query OData composes around.</summary>
public sealed class SourceTests
{
    private const string Model = """
        public enum OrderStatus : short { New, Paid }

        public sealed class OrderLineDto
        {
            public int Id { get; init; }
            public int OrderId { get; init; }
        }

        public sealed class CustomerDto
        {
            public string Name { get; init; } = "";
        }

        public sealed record OrderDto
        {
            public int Id { get; init; }
            public string Number { get; init; } = "";
            public decimal Total { get; init; }
            public OrderStatus Status { get; init; }
            public string? CustomerName { get; init; }

            // Navigations (ADR 0004 D8): filled from child sources, bound to no column.
            public List<OrderLineDto> Lines { get; init; } = new();
            public CustomerDto? Customer { get; init; }

            [SqlIgnore]
            public string Note { get; init; } = "";
        }
        """;

    // tenantId twice, an enum and an array.
    private const string OrdersSql = """
        select o.id, o.number, o.total, o.status, c.name as customer_name
        from shop.orders o
        join shop.customers c on c.id = o.customer_id and c.tenant_id = @tenantId
        where o.tenant_id = @tenantId and o.status <> @status and o.id <> all(@excluded)
        """;

    private const string Orders = $$"""
            [Sql(@"{{OrdersSql}}")]
            public static partial SqlSource<OrderDto> Orders(PostgresSession session, int tenantId, OrderStatus status, long[] excluded);
        """;

    private static readonly string _ordersDescription = Describe("Shop.OrderData.Orders", OrdersSql, [("tenantId", "integer"), ("status", "smallint"), ("excluded", "bigint[]")],
        ("id", "integer", "not null"), ("number", "character varying", "not null"), ("total", "numeric", "not null"), ("status", "smallint", "not null"), ("customer_name", "text", ""));

    private static string Source(string body) => Usings + "\nnamespace Shop;\n" + Model + "\npublic static partial class OrderData\n{\n" + body + "\n}\n";

    private static GeneratorRun RunDescribed(string body, params string[] descriptions) =>
        Run(Source(body), Usings + "\n" + string.Join("\n", descriptions));

    [Fact]
    public Task Snapshot_of_a_described_source()
    {
        var run = RunDescribed(Orders, _ordersDescription);

        run.GeneratorDiagnostics.Should().BeEmpty();
        run.CompilationErrors.Should().BeEmpty();
        return Verifier.Verify(run.GeneratedSources.Single(), extension: "cs").UseDirectory("Snapshots");
    }

    [Fact]
    public void A_parameter_used_twice_has_one_slot_and_navigations_bind_to_no_column()
    {
        var code = RunDescribed(Orders, _ordersDescription).GeneratedSources.Single();

        code.Should().Contain("new int[] { 0, 0, 1, 2 }", "tenantId is used twice, then status and excluded");
        code.Should().Contain("new global::OpenAutoMapper.Sql.Composition.SqlSourceColumn(@\"CustomerName\", @\"customer_name\", @\"text\", true)", "unknown nullability is nullable");
        code.Should().NotContain("Lines").And.NotContain("\"Customer\"").And.NotContain("Note");
        code.Should().Contain("Returns = \"rows\"", "oam sql prepare and verify check a source's columns by name");
    }

    [Fact]
    public Task Snapshot_of_an_undescribed_source()
    {
        var run = Run(Source(Orders));

        run.Ids().Should().Equal("OMSQL021");
        run.CompilationErrors.Should().BeEmpty();
        return Verifier.Verify(run.GeneratedSources.Single(), extension: "cs").UseDirectory("Snapshots");
    }

    [Fact]
    public void A_source_without_parameters_passes_an_empty_array_and_a_trailing_comment_ends_on_a_new_line()
    {
        const string sql = "select o.id from shop.orders o -- every order";
        var body = $$"""
                public sealed record IdDto(int Id);
                [Sql("{{sql}}")]
                public static partial SqlSource<IdDto> Ids(PostgresSession session);
            """;

        var run = RunDescribed(body, Describe("Shop.OrderData.Ids", sql, [], ("id", "integer", "not null")));

        run.GeneratorDiagnostics.Should().BeEmpty();
        run.CompilationErrors.Should().BeEmpty();
        var code = run.GeneratedSources.Single();
        code.Should().Contain("new global::OpenAutoMapper.Sql.Composition.SqlTemplate(new string[] { @\"select o.id from shop.orders o -- every order\n\" }, new int[] { })");
        code.Should().Contain("global::System.Array.Empty<global::OpenAutoMapper.Sql.Composition.SqlParam>()");
    }

    [Theory]
    [InlineData("select o.id from shop.orders o; select 1", "it has 2 statements")]
    [InlineData("update shop.orders set total = 0 returning id", "its statement is not a SELECT")]
    public void OMSQL023_the_base_must_be_one_select(string sql, string reason)
    {
        var run = Run(Source(IdSource(sql)));

        run.GeneratorDiagnostics.Should().ContainSingle(d => d.Id == "OMSQL023").Which.GetMessage(CultureInfo.InvariantCulture).Should().Contain(reason);
        run.GeneratedSources.Single().Should().Contain("throw new global::System.InvalidOperationException");
        run.CompilationErrors.Should().BeEmpty();
    }

    [Theory]
    [InlineData("select o.id from shop.orders o order by o.id", "ORDER BY")]
    [InlineData("select o.id from shop.orders o limit 10 offset 5", "LIMIT, OFFSET")]
    [InlineData("select o.id from shop.orders o offset 5 rows fetch first 10 rows only", "OFFSET, FETCH")]
    [InlineData("select o.id into temp t from shop.orders o", "INTO")]
    public void OMSQL024_the_base_neither_sorts_nor_pages_at_its_top_level(string sql, string clauses)
    {
        var run = Run(Source(IdSource(sql)));

        run.GeneratorDiagnostics.Should().ContainSingle(d => d.Id == "OMSQL024").Which.GetMessage(CultureInfo.InvariantCulture).Should().Contain(clauses);
    }

    [Theory]
    [InlineData("select o.id from (select id from shop.orders order by id limit 5) o")]
    [InlineData("select o.id, row_number() over (order by o.id) as limit from shop.orders o")]
    [InlineData("with recent as (select id from shop.orders order by id desc limit 10) select r.id from recent r")]
    [InlineData("select o.id from shop.quotas o where o.limit > 5 and o . offset < 2")]
    public void Sorting_and_paging_inside_parentheses_or_a_cte_are_allowed(string sql)
    {
        Run(Source(IdSource(sql))).Ids().Should().Equal("OMSQL021");
    }

    [Theory]
    [InlineData("select * from shop.orders o")]
    [InlineData("select o.* from shop.orders o")]
    public void OMSQL008_a_base_lists_its_columns(string sql)
    {
        Run(Source(IdSource(sql))).Ids().Should().Contain("OMSQL008");
    }

    [Fact]
    public void OMSQL009_and_OMSQL019_unnamed_and_duplicate_columns_are_described_errors()
    {
        const string sql = "select o.id, o.id, o.total + 1 from shop.orders o";
        var description = Describe("Shop.OrderData.Ids", sql, [], ("id", "integer", "not null"), ("id", "integer", "not null"), ("?column?", "numeric", ""));

        RunDescribed(IdSource(sql), description).Ids().Should().BeEquivalentTo(["OMSQL019", "OMSQL009"]);
    }

    [Fact]
    public void A_readable_member_still_needs_its_column()
    {
        const string sql = "select o.id from shop.orders o";
        var body = $$"""
                public sealed record Two(int Id, string Number);
                [Sql("{{sql}}")]
                public static partial SqlSource<Two> Ids(PostgresSession session);
            """;

        RunDescribed(body, Describe("Shop.OrderData.Ids", sql, [], ("id", "integer", "not null"))).Ids().Should().Equal("OMSQL011");
    }

    [Theory]
    [InlineData("public static partial SqlSource<IdDto> Ids(ISqlSession session);", "takes PostgresSession first, not ISqlSession")]
    [InlineData("public static partial SqlSource<IdDto> Ids(PostgresSession session, CancellationToken cancellationToken);", "takes no CancellationToken")]
    [InlineData("public static partial SqlSource<int> Ids(PostgresSession session);", "takes a class or record T")]
    public void OMSQL002_the_shape_of_a_source(string declaration, string reason)
    {
        var body = $$"""
                public sealed record IdDto(int Id);
                [Sql("select o.id from shop.orders o")]
                {{declaration}}
            """;

        var run = Run(Source(body));

        run.GeneratorDiagnostics.Should().ContainSingle(d => d.Id == "OMSQL002").Which.GetMessage(CultureInfo.InvariantCulture).Should().Contain(reason);
        run.CompilationErrors.Should().BeEmpty();
    }

    [Fact]
    public void A_navigation_member_of_another_return_kind_stays_an_error()
    {
        var body = """
                [Sql("select o.id, o.number, o.total, o.status, c.name as customer_name from shop.orders o join shop.customers c on c.id = o.customer_id")]
                public static partial Task<IReadOnlyList<OrderDto>> ListAsync(PostgresSession session, CancellationToken cancellationToken);
            """;

        Run(Source(body)).Ids().Should().Contain("OMSQL012");
    }

    // ADR 0004 P4 declares one base per provider, with the same name, in one class: each generator writes its own.
    [Fact]
    public void One_class_can_declare_a_source_per_provider()
    {
        const string pgSql = "select o.id, o.number from shop.orders o where o.tenant_id = @tenantId";
        var body = $$"""
                public sealed record NumberDto(int Id, string Number);
                [Sql("{{pgSql}}")]
                public static partial SqlSource<NumberDto> Numbers(PostgresSession session, int tenantId);
                [Sql("SELECT o.Id, o.Number FROM dbo.Orders AS o WHERE o.TenantId = @tenantId")]
                public static partial SqlSource<NumberDto> Numbers(OpenAutoMapper.Sql.SqlServer.SqlServerSession session, int tenantId);
            """;
        const string metadata = """
            using OpenAutoMapper.Sql;
            [assembly: SqlMetadata]
            [assembly: SqlColumn("dbo", "Orders", "Id", "int")]
            [assembly: SqlColumn("dbo", "Orders", "Number", "varchar(20)")]
            [assembly: SqlColumn("dbo", "Orders", "TenantId", "int")]
            """;
        var description = Usings + "\n" + Describe("Shop.OrderData.Numbers", pgSql, [("tenantId", "integer")], ("id", "integer", "not null"), ("number", "character varying", "not null"));

        var run = Run([Source(body), description, metadata], withSqlServer: true, includeSqlServerGenerator: true);

        run.GeneratorDiagnostics.Should().BeEmpty();
        run.CompilationErrors.Should().BeEmpty();
        run.GeneratedSources.Should().HaveCount(2);
        run.GeneratedSources.Should().ContainSingle(c => c.Contains("PostgresDialect.Instance", StringComparison.Ordinal) && c.Contains("NpgsqlParameter<int>", StringComparison.Ordinal));
        run.GeneratedSources.Should().ContainSingle(c => c.Contains("SqlServerDialect.Instance", StringComparison.Ordinal) && c.Contains("SqlDbType.Int", StringComparison.Ordinal));
    }

    private static string IdSource(string sql) => $$"""
            public sealed record IdDto(int Id);
            [Sql("{{sql}}")]
            public static partial SqlSource<IdDto> Ids(PostgresSession session);
        """;
}
