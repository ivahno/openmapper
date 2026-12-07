using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using OpenAutoMapper.Cli.Scaffold;
using OpenAutoMapper.Sql.Schema;
using OpenAutoMapper.Sql.SqlServer.Generator;
using VerifyXunit;
using Xunit;

namespace OpenAutoMapper.Cli.Tests;

public sealed class NamesTests
{
    [Theory]
    [InlineData("Display Name", "DisplayName")]
    [InlineData("Region.Code", "RegionCode")]
    [InlineData("is_active", "IsActive")]
    [InlineData("ItemId", "ItemId")]
    [InlineData("class", "Class")]
    [InlineData("2ndLine", "_2ndLine")]
    [InlineData("vw_ItemWithWarehouse", "VwItemWithWarehouse")]
    [InlineData("---", "Column")]
    public void Identifiers(string sql, string csharp) => Names.Identifier(sql).Should().Be(csharp);

    [Fact]
    public void Members_are_unique_and_never_the_type_name()
    {
        Names.Members("Order", ["Order", "Region Code", "Region.Code", "RegionCode"]).Should().Equal("Order1", "RegionCode", "RegionCode1", "RegionCode2");
    }

    [Theory]
    [InlineData("dbo.It*", "dbo.Item", true)]
    [InlineData("It?m", "Item", true)]
    [InlineData("item", "Item", true)]
    [InlineData("Item", "ItemAudit", false)]
    public void Wildcards(string pattern, string name, bool matches) => Names.Matches(pattern, name).Should().Be(matches);
}

/// <summary>Golden files for an awkward table, and proof that the written code works with the generator.</summary>
public sealed class ScaffoldWriterTests
{
    internal static readonly CatalogTable _awkward = new("sales", "Order", false,
    [
        new CatalogColumn("OrderId", "int", false, IsKey: true, IsIdentity: true),
        new CatalogColumn("Display Name", "nvarchar(50)", true),
        new CatalogColumn("Region.Code", "char(3)", false),
        new CatalogColumn("Region Code", "varchar(5)", false),
        new CatalogColumn("Order", "varchar(20)", false),
        new CatalogColumn("2ndLine", "varchar(10)", true),
        new CatalogColumn("class", "bit", false),
        new CatalogColumn("Payload", "sql_variant", true),
        new CatalogColumn("RV", "timestamp", false, IsRowVersion: true),
        new CatalogColumn("Total", "decimal(12,2)", true, IsComputed: true),
        new CatalogColumn("ShippedOn", "date", true),
        new CatalogColumn("At", "datetime2(7)", false),
        new CatalogColumn("Bytes", "varbinary(max)", true),
        new CatalogColumn("Say \"hi\"", "nvarchar(10)", true),
    ]);

    private static readonly CatalogTable _view = new("dbo", "vw_Orders", true, [new CatalogColumn("OrderId", "int", false)]);

    [Fact]
    public Task Metadata_file() => Verifier.Verify(CSharpWriter.Metadata([_awkward, _view], "dbo"), extension: "cs").UseDirectory("Snapshots");

    [Fact]
    public Task Class_with_nullable_annotations() =>
        Verifier.Verify(CSharpWriter.RowType("Order", "A row of table [sales].[Order]", _awkward.Columns, new WriterOptions("Shop.Data", false, true)), extension: "cs").UseDirectory("Snapshots");

    [Fact]
    public Task Record_without_nullable_annotations() =>
        Verifier.Verify(CSharpWriter.RowType("Order", "A row of table [sales].[Order]", _awkward.Columns, new WriterOptions("Shop.Data", true, false)), extension: "cs").UseDirectory("Snapshots");

    [Fact]
    public Task Stub() => Verifier.Verify(CSharpWriter.Stub("TotalsResult", "A row of the result of procedure [dbo].[Totals]", "uses a temp table", new WriterOptions("Shop.Data", false, true)), extension: "cs").UseDirectory("Snapshots");

    // A procedure's result can't be aliased and maps by name (found in OM8): members keep every column name that is
    // already a C# identifier, underscores included; a column that isn't one gets a note saying to rename it there.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Procedure_results_keep_column_names_that_are_identifiers(bool records)
    {
        var columns = new[]
        {
            new CatalogColumn("is_flag_1", "bit", false, false, false, false, false),
            new CatalogColumn("Total Amount", "decimal(12,2)", true, false, false, false, false),
            new CatalogColumn("class", "int", false, false, false, false, false),
        };

        var procedure = CSharpWriter.RowType("TotalsResult", "A row of the result of procedure [dbo].[Totals]", columns, new WriterOptions("Shop.Data", records, true), procedure: true);
        var table = CSharpWriter.RowType("Totals", "A row of table [dbo].[Totals]", columns, new WriterOptions("Shop.Data", records, true));

        procedure.Should().Contain(" is_flag_1").And.Contain(" @class").And.Contain(" TotalAmount")
            .And.Contain("can't be aliased: name the column TotalAmount in the procedure").And.NotContain("select it AS");
        CSharpSyntaxTree.ParseText(procedure).GetDiagnostics().Should().BeEmpty();
        table.Should().Contain(" IsFlag1").And.Contain("select it AS IsFlag1");
    }

    // SQL Server's reason quotes the statement, line breaks included (found in OM8): the comment must stay one comment.
    [Fact]
    public void A_stub_whose_reason_spans_lines_still_parses()
    {
        const string reason = "The metadata could not be determined because statement 'Select @count = count(*)\r\n\tFrom #current' in procedure 'Totals' uses a temp table. (error 11526)";

        var stub = CSharpWriter.Stub("TotalsResult", "A row of the result of procedure [dbo].[Totals]", reason, new WriterOptions("Shop.Data", false, true));

        CSharpSyntaxTree.ParseText(stub).GetDiagnostics().Should().BeEmpty();
        stub.Should().Contain("'Select @count = count(*) From #current' in procedure");
    }

    [Fact]
    public void Skipped_columns_with_line_breaks_stay_inside_a_single_comment()
    {
        var columns = new[]
        {
            new CatalogColumn("Id", "int", false),
            new CatalogColumn("Geo\r\nEvil()", "custom\ntype", true),
        };

        var code = CSharpWriter.RowType("Place", "A row of table [dbo].[Place]", columns, new WriterOptions("Shop.Data", false, true));

        CSharpSyntaxTree.ParseText(code).GetDiagnostics().Should().BeEmpty();
        code.Should().Contain("// Column [Geo Evil()] (custom type) has no supported C# type and was skipped.");
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public void Scaffolded_code_compiles_with_the_generator_and_a_query_over_every_column(bool records, bool nullable)
    {
        var options = new WriterOptions("Shop.Data", records, nullable);
        var query = (nullable ? "#nullable enable\n" : "") + """
            using System.Threading;
            using System.Threading.Tasks;
            using OpenAutoMapper.Sql;

            namespace Shop.Data;

            public static partial class Queries
            {
                [Sql("SELECT OrderId, [Display Name] AS DisplayName, [Region.Code] AS RegionCode, [Region Code] AS RegionCode1, [Order] AS Order1, [2ndLine] AS _2ndLine, class AS Class, RV, Total, ShippedOn, At, Bytes, [Say \"hi\"] AS SayHi FROM sales.[Order] WHERE OrderId = @id;")]
                public static partial Task<Order?> OrderAsync(ISqlSession session, int id, CancellationToken cancellationToken);
            }
            """;
        if (!nullable)
        {
            query = query.Replace("Task<Order?>", "Task<Order>", StringComparison.Ordinal);
        }

        var sources = new[] { CSharpWriter.Metadata([_awkward, _view], "dbo"), CSharpWriter.RowType("Order", "A row", _awkward.Columns, options), query };
        var compilation = CSharpCompilation.Create(
            "Scaffolded",
            sources.Select((s, i) => CSharpSyntaxTree.ParseText(s, new CSharpParseOptions(LanguageVersion.Latest), path: $"Source{i}.cs")),
            _references.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: nullable ? NullableContextOptions.Enable : NullableContextOptions.Disable));
        CSharpGeneratorDriver.Create(new SqlServerGenerator()).RunGeneratorsAndUpdateCompilation(compilation, out var output, out var generatorDiagnostics);

        generatorDiagnostics.Should().BeEmpty();
        output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Warning && d.Location.IsInSource).Should().BeEmpty("scaffolded and generated code compile without warnings");
    }

    [Fact]
    public void The_metadata_file_reads_back_as_the_catalog()
    {
        var file = Path.Combine(Path.GetTempPath(), $"oam-{Guid.NewGuid():N}.cs");
        File.WriteAllText(file, CSharpWriter.Metadata([_awkward, _view], "dbo"));
        try
        {
            var read = MetadataFileReader.Read([file]);

            read.Problems.Should().BeEmpty();
            read.Duplicates.Should().BeEmpty();
            read.MetadataMarkers.Should().Be(1);
            read.Tables.Should().HaveCount(2);
            read.Tables.Single(t => t.Name == "sales.Order").Columns.Should().Equal(
                _awkward.Columns.Select(c => new MetadataColumn(c.Name, c.IsRowVersion ? "rowversion" : c.StoreType, c.IsNullable)));
        }
        finally
        {
            File.Delete(file);
        }
    }

    internal static readonly Lazy<List<MetadataReference>> _references = new(() =>
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))
            .ToList());
}
