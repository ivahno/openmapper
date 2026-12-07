using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using OpenAutoMapper.Sql;
using OpenAutoMapper.Sql.Schema;
using OpenAutoMapper.Sql.SqlServer;
using OpenAutoMapper.Sql.Testing;
using Xunit;

[assembly: SqlQuery("Tests.Q.Rows", "SELECT Id, Name FROM dbo.T WHERE Id = @id;", Returns = "rows",
    ParameterNames = ["@id", "@ids"], ParameterTypes = ["int", "dbo.IntList"], ParameterIsTable = [false, true],
    ColumnNames = ["Id", "Name"], ColumnTypes = ["int", ""], ColumnTargets = ["Int32", "String?"])]
[assembly: SqlQuery("Tests.Q.Count", "SELECT COUNT(*) FROM dbo.T;", Returns = "scalar",
    ColumnNames = [""], ColumnTypes = [""], ColumnTargets = ["Int32"])]

namespace OpenAutoMapper.Sql.Tests;

public sealed class QueryRegistryTests
{
    [Fact]
    public void Reads_every_field_of_the_registry_ordered_by_name()
    {
        var queries = QueryRegistry.Read(typeof(QueryRegistryTests).Assembly);

        queries.Select(q => q.Name).Should().Equal("Tests.Q.Count", "Tests.Q.Rows");
        var rows = queries[1];
        rows.Returns.Should().Be("rows");
        rows.ReturnsRows.Should().BeTrue();
        rows.Parameters.Should().Equal(new RegisteredParameter("@id", "int", false), new RegisteredParameter("@ids", "dbo.IntList", true));
        rows.Columns.Should().Equal(new RegisteredColumn("Id", "int", "Int32"), new RegisteredColumn("Name", "", "String?"));
        rows.Columns[1].AcceptsNull.Should().BeTrue();
        rows.Columns[1].Kind.Should().Be("String");
        queries[0].Parameters.Should().BeEmpty();
        QueryRegistry.Names(typeof(QueryRegistryTests).Assembly).Should().Equal("Tests.Q.Count", "Tests.Q.Rows");
        QueryRegistry.Get(typeof(QueryRegistryTests).Assembly, "Tests.Q.Rows").Should().Be(rows);
    }

    [Fact]
    public void An_unknown_name_says_which_assembly_it_looked_in()
    {
        var get = () => QueryRegistry.Get(typeof(QueryRegistryTests).Assembly, "Nope");

        get.Should().Throw<ArgumentException>().WithMessage("*Nope*OpenAutoMapper.Sql.Tests*");
    }
}

public sealed class SchemaVerifierTests
{
    private static readonly RegisteredQuery _rows = new(
        "Q.Rows",
        "SELECT ...",
        "rows",
        [new RegisteredParameter("@sku", "varchar(20)", false), new RegisteredParameter("@ids", "dbo.IntList", true, IsExplicit: true)],
        [new RegisteredColumn("Id", "int", "Int32", "not null"), new RegisteredColumn("Name", "nvarchar(50)", "String?", "null"), new RegisteredColumn("Total", "", "Decimal")]);

    private static readonly IReadOnlyList<DescribedColumn> _matching =
    [
        new(0, "Id", "int", false),
        new(1, "Name", "nvarchar(50)", true),
        new(2, "Total", "decimal(12,2)", false),
    ];

    [Fact]
    public async Task A_matching_description_passes()
    {
        var report = await Verify(_rows, _matching, [new("@sku", "varchar(20)")]);

        report.Outcome.Should().Be(QueryOutcome.Passed);
        report.Findings.Should().BeEmpty();
        report.CheckedBy.Should().Be("described");
    }

    [Fact]
    public async Task A_missing_column_fails_and_lists_what_the_database_returns()
    {
        var report = await Verify(_rows, [_matching[0], _matching[2]]);

        report.Outcome.Should().Be(QueryOutcome.Failed);
        report.Errors.Single().Message.Should().Contain("Column 'Name' is not in the result").And.Contain("Id, Total");
    }

    [Fact]
    public async Task A_changed_known_type_fails_even_when_it_still_fits()
    {
        var report = await Verify(_rows, [_matching[0], _matching[1] with { StoreType = "nvarchar(80)" }, _matching[2]]);

        report.Errors.Single().Message.Should().Contain("is nvarchar(80) in the database but was nvarchar(50)")
            .And.Contain("regenerate the table metadata")
            .And.NotContain("can't be read");

        var postgresReport = await Verify(_rows with { Provider = "postgres" }, [_matching[0], _matching[1] with { StoreType = "nvarchar(80)" }, _matching[2]]);
        postgresReport.Errors.Single().Message.Should().Contain("run oam sql prepare")
            .And.NotContain("regenerate the table metadata");
    }

    [Fact]
    public async Task A_type_that_does_not_fit_fails()
    {
        var report = await Verify(_rows, [_matching[0], _matching[1], _matching[2] with { StoreType = "varchar(10)" }]);

        report.Errors.Single().Message.Should().Contain("Column 'Total' is varchar(10) in the database and can't be read into Decimal");
    }

    [Fact]
    public async Task Nullable_in_the_database_is_an_error_when_the_build_knew_not_null_and_a_warning_otherwise()
    {
        var known = await Verify(_rows, [_matching[0] with { IsNullable = true }, _matching[1], _matching[2]]);
        var expression = await Verify(_rows, [_matching[0], _matching[1], _matching[2] with { IsNullable = true }]);

        known.Outcome.Should().Be(QueryOutcome.Failed);
        known.Errors.Single().Message.Should().Contain("Column 'Id' can be NULL in the database");
        expression.Outcome.Should().Be(QueryOutcome.Passed);
        expression.Warnings.Single().Message.Should().Contain("Column 'Total' may be NULL");
    }

    [Fact]
    public async Task An_extra_column_is_a_warning()
    {
        var report = await Verify(_rows, [.. _matching, new DescribedColumn(3, "Added", "bit", false)]);

        report.Outcome.Should().Be(QueryOutcome.Passed);
        report.Warnings.Single().Message.Should().Contain("'Added'");
    }

    [Fact]
    public async Task A_parameter_the_database_types_differently_fails_but_lengths_may_differ()
    {
        var unicode = await Verify(_rows, _matching, [new("@sku", "nvarchar(20)")]);
        var longer = await Verify(_rows, _matching, [new("@sku", "varchar(40)")]);

        unicode.Errors.Single().Message.Should().Contain("Parameter '@sku' is sent as varchar(20), but the database expects nvarchar(20)");
        longer.Outcome.Should().Be(QueryOutcome.Passed);
    }

    [Fact]
    public async Task A_SqlParam_override_that_differs_from_the_inferred_type_is_a_warning()
    {
        var query = _rows with { Parameters = [new RegisteredParameter("@sku", "nvarchar(20)", false, IsExplicit: true)] };

        var report = await Verify(query, _matching, [new("@sku", "varchar(20)")]);

        report.Outcome.Should().Be(QueryOutcome.Passed);
        report.Warnings.Single().Message.Should().Contain("as its [SqlParam] says");
    }

    [Fact]
    public async Task An_unnamed_column_of_a_list_is_matched_by_position()
    {
        var list = _rows with { Columns = [new RegisteredColumn("", "", "Int32")] };

        var report = await Verify(list, [new DescribedColumn(0, "ItemId", "int", false), new DescribedColumn(1, "Sku", "varchar(20)", false)]);

        report.Outcome.Should().Be(QueryOutcome.Passed);
        report.Warnings.Single().Message.Should().Contain("'Sku'");
    }

    // A query without a description lists its members; the reader meets snake_case columns ignoring underscores,
    // and so does verify.
    [Fact]
    public async Task Members_of_a_query_without_a_description_meet_snake_case_columns()
    {
        var undescribed = _rows with { Columns = [new RegisteredColumn("ItemId", "", "Int32"), new RegisteredColumn("AddedOn", "", "DateTime")] };

        var report = await Verify(undescribed, [new DescribedColumn(0, "item_id", "int", false), new DescribedColumn(1, "added_on", "datetime2", false)]);

        report.Outcome.Should().Be(QueryOutcome.Passed);
        report.Findings.Should().BeEmpty();
    }

    [Fact]
    public async Task No_permission_is_inconclusive()
    {
        var report = await new SchemaVerifier(new FakeDescriber { Failure = new SqlDescribeException(DescribeFailure.PermissionDenied, "The UPDATE permission was denied") }).VerifyAsync(_rows);

        report.Outcome.Should().Be(QueryOutcome.Inconclusive);
        report.Findings.Single().Message.Should().Contain("permission");
    }

    [Fact]
    public async Task A_table_is_compared_column_by_column()
    {
        var table = new TableMetadata("dbo", "T", [new MetadataColumn("Id", "int", false), new MetadataColumn("Name", "varchar(20)", true), new MetadataColumn("Code", "char(3)", false), new MetadataColumn("Gone", "bit", false)]);
        var describer = new FakeDescriber
        {
            Table =
            [
                new DescribedColumn(0, "Id", "int", true),
                new DescribedColumn(1, "Name", "nvarchar(20)", false),
                new DescribedColumn(2, "Code", "char(3)", false),
                new DescribedColumn(3, "Added", "bit", false),
            ],
        };

        var report = await new SchemaVerifier(describer).VerifyAsync(table);

        report.Outcome.Should().Be(QueryOutcome.Failed);
        report.Name.Should().Be("dbo.T");
        report.Errors.Select(e => e.Message).Should().HaveCount(3)
            .And.Contain(m => m.StartsWith("Column 'Id' can be NULL in the database", StringComparison.Ordinal))
            .And.Contain(m => m.StartsWith("Column 'Name' is nvarchar(20) in the database but varchar(20)", StringComparison.Ordinal))
            .And.Contain(m => m.StartsWith("Column 'Gone' is not in the database", StringComparison.Ordinal));
        report.Warnings.Single().Message.Should().Contain("'Name' is NOT NULL in the database but nullable in the metadata");
        report.Findings.Single(f => f.Severity == FindingSeverity.Info).Message.Should().Contain("'Added'");
    }

    [Fact]
    public async Task A_missing_table_fails()
    {
        var report = await new SchemaVerifier(new FakeDescriber()).VerifyAsync(new TableMetadata("dbo", "Gone", [new MetadataColumn("Id", "int", false)]));

        report.Errors.Single().Message.Should().Be("The database has no table or view dbo.Gone.");
    }

    [Fact]
    public async Task Parameters_it_could_not_infer_are_an_info()
    {
        var report = await Verify(_rows, _matching, [], note: "@sku: used more than once");

        report.Outcome.Should().Be(QueryOutcome.Passed);
        report.Findings.Single().Should().Be(new QueryFinding(FindingSeverity.Info, "Some parameter types were not checked: @sku: used more than once"));
    }

    [Fact]
    public async Task A_scalar_is_checked_by_position_and_may_be_null()
    {
        var scalar = _rows with { Returns = "scalar", Columns = [new RegisteredColumn("", "", "Int32")] };

        var ok = await Verify(scalar, [new DescribedColumn(0, "", "int", true)]);
        var wrong = await Verify(scalar, [new DescribedColumn(0, "", "bigint", false)]);

        ok.Outcome.Should().Be(QueryOutcome.Passed);
        wrong.Errors.Single().Message.Should().Contain("The first column is bigint in the database and can't be read into Int32");
    }

    [Fact]
    public async Task A_row_count_with_a_result_set_is_a_warning_and_rows_without_one_fail()
    {
        var count = await Verify(_rows with { Returns = "rowcount", Columns = [] }, [new DescribedColumn(0, "x", "int", false)]);
        var none = await Verify(_rows, []);

        count.Outcome.Should().Be(QueryOutcome.Passed);
        count.Warnings.Should().ContainSingle();
        none.Errors.Single().Message.Should().Contain("returns no result set");
    }

    [Fact]
    public async Task A_compile_error_fails()
    {
        var describer = new FakeDescriber { Failure = new SqlDescribeException(DescribeFailure.CompileError, "Invalid column name 'Name'.") };

        var report = await new SchemaVerifier(describer).VerifyAsync(_rows);

        report.Outcome.Should().Be(QueryOutcome.Failed);
        report.Errors.Single().Message.Should().Contain("no longer compiles").And.Contain("Invalid column name");
    }

    [Fact]
    public async Task An_undescribable_query_runs_only_on_a_fixture_and_only_when_allowed()
    {
        var failure = new SqlDescribeException(DescribeFailure.NotDescribable, "uses a temp table");
        var fixture = new FakeDescriber { Failure = failure, IsFixture = true, Executed = _matching };
        var unmarked = new FakeDescriber { Failure = failure, IsFixture = false, Executed = _matching };
        var disabled = new FakeDescriber { Failure = failure, IsFixture = true, Executed = _matching };

        var ran = await new SchemaVerifier(fixture).VerifyAsync(_rows);
        var refused = await new SchemaVerifier(unmarked).VerifyAsync(_rows);
        var off = await new SchemaVerifier(disabled, new SchemaVerifierOptions { RunUndescribableOnFixture = false }).VerifyAsync(_rows);

        ran.Outcome.Should().Be(QueryOutcome.Passed);
        ran.CheckedBy.Should().Be("run on a fixture (rolled back)");
        fixture.ExecuteCalls.Should().Be(1);
        refused.Outcome.Should().Be(QueryOutcome.Inconclusive);
        unmarked.ExecuteCalls.Should().Be(0);
        off.Outcome.Should().Be(QueryOutcome.Inconclusive);
        disabled.FixtureChecks.Should().Be(0);
        disabled.ExecuteCalls.Should().Be(0);
    }

    [Fact]
    public async Task ThrowIfFailed_throws_for_failed_and_inconclusive_unless_allowed()
    {
        var failed = await Verify(_rows, []);
        var inconclusive = await new SchemaVerifier(new FakeDescriber { Failure = new SqlDescribeException(DescribeFailure.NotDescribable, "x") }).VerifyAsync(_rows);

        failed.Invoking(r => r.ThrowIfFailed()).Should().Throw<SchemaMismatchException>().Which.Report.Should().Be(failed);
        inconclusive.Invoking(r => r.ThrowIfFailed()).Should().Throw<SchemaMismatchException>();
        inconclusive.Invoking(r => r.ThrowIfFailed(allowInconclusive: true)).Should().NotThrow();
        failed.ToString().Should().StartWith("Q.Rows: failed (described)").And.Contain("error: It returns no result set");
    }

    private static Task<QueryReport> Verify(RegisteredQuery query, IReadOnlyList<DescribedColumn> columns, IReadOnlyList<DescribedParameter>? parameters = null, string? note = null) =>
        new SchemaVerifier(new FakeDescriber { Description = new QueryDescription(columns, parameters ?? [], note) }).VerifyAsync(query);

    /// <summary>Type rules of the SQL Server describer; a database fake for everything else.</summary>
    private sealed class FakeDescriber : ISqlSchemaDescriber
    {
        private readonly SqlServerSchemaDescriber _rules = new(new SqlServerSession(new SqlConnection()));

        public QueryDescription? Description { get; init; }

        public SqlDescribeException? Failure { get; init; }

        public bool IsFixture { get; init; }

        public IReadOnlyList<DescribedColumn> Executed { get; init; } = [];

        public int ExecuteCalls { get; private set; }

        public int FixtureChecks { get; private set; }

        public IReadOnlyList<DescribedColumn>? Table { get; init; }

        public Task<IReadOnlyList<DescribedColumn>?> DescribeTableAsync(string schema, string table, CancellationToken cancellationToken) => Task.FromResult(Table);

        public Task<QueryDescription> DescribeAsync(RegisteredQuery query, CancellationToken cancellationToken) =>
            Failure is not null ? Task.FromException<QueryDescription>(Failure) : Task.FromResult(Description!);

        public Task<bool> IsFixtureAsync(CancellationToken cancellationToken)
        {
            FixtureChecks++;
            return Task.FromResult(IsFixture);
        }

        public Task<IReadOnlyList<DescribedColumn>> ExecuteForShapeAsync(RegisteredQuery query, CancellationToken cancellationToken)
        {
            ExecuteCalls++;
            return Task.FromResult(Executed);
        }

        public bool Fits(string storeType, string kind) => _rules.Fits(storeType, kind);

        public bool SameType(string expected, string described) => _rules.SameType(expected, described);

        public bool ParameterTypesAgree(string given, string inferred) => _rules.ParameterTypesAgree(given, inferred);
    }
}

public sealed class SqlServerTypeRuleTests
{
    private static readonly SqlServerSchemaDescriber _rules = new(new SqlServerSession(new SqlConnection()));

    [Theory]
    [InlineData("rowversion", "timestamp", true)]
    [InlineData("varchar(20)", "VARCHAR (20)", true)]
    [InlineData("decimal(12,2)", "decimal(12, 2)", true)]
    [InlineData("varchar(20)", "varchar(30)", false)]
    [InlineData("datetime2(7)", "datetime2(3)", false)]
    [InlineData("datetime2", "datetime2(7)", true)]
    [InlineData("time", "time(7)", true)]
    [InlineData("decimal", "decimal(18,0)", true)]
    [InlineData("numeric(9)", "numeric(9,0)", true)]
    [InlineData("varchar", "varchar(1)", true)]
    [InlineData("float(53)", "float", true)]
    [InlineData("float(24)", "real", true)]
    public void Same_type(string expected, string described, bool same) => _rules.SameType(expected, described).Should().Be(same);

    [Theory]
    [InlineData("varchar(20)", "varchar(40)", true)]
    [InlineData("varchar(3)", "char(3)", true)]
    [InlineData("nvarchar(10)", "nchar(10)", true)]
    [InlineData("rowversion", "binary(8)", true)]
    [InlineData("int", "bigint", true)]
    [InlineData("decimal(12,2)", "numeric(18,4)", true)]
    [InlineData("varchar(20)", "nvarchar(20)", false)]
    [InlineData("nvarchar(20)", "varchar(20)", false)]
    [InlineData("date", "datetime2(7)", false)]
    [InlineData("datetime", "datetime2(7)", false)]
    [InlineData("int", "varchar(10)", false)]
    public void Parameter_types_agree(string given, string inferred, bool agree) => _rules.ParameterTypesAgree(given, inferred).Should().Be(agree);

    [Theory]
    [InlineData("tinyint", "Enum", true)]
    [InlineData("tinyint", "Int32", false)]
    [InlineData("date", "DateOnly", true)]
    [InlineData("datetime2(7)", "DateOnly", false)]
    [InlineData("timestamp", "Bytes", true)]
    [InlineData("nvarchar(max)", "String", true)]
    [InlineData("geography", "String", false)]
    public void Fits(string storeType, string kind, bool fits) => _rules.Fits(storeType, kind).Should().Be(fits);
}
