using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using VerifyXunit;
using Xunit;

namespace OpenAutoMapper.Sql.SqlServer.Generator.Tests;

/// <summary>Readers for runtime SQL, OUTPUT through a table variable, stubs, snapshots, both generators.</summary>
public sealed class CompletionTests
{
    private const string Members = """
        [Sql("SELECT ItemId AS Id, Sku AS Code FROM dbo.Item WHERE Sku = @sku;")]
        public static partial Task<IdCode?> Row(ISqlSession s, string sku, CancellationToken ct);

        [Sql("UPDATE dbo.Shipment SET Quantity = @quantity OUTPUT INSERTED.RV WHERE ShipmentNo = @no AND RV = @rv;")]
        public static partial Task<byte[]?> CompareAndSet(ISqlSession s, int quantity, string no, byte[] rv, CancellationToken ct);

        [Sql("MERGE dbo.Shipment AS t USING (SELECT @no AS ShipmentNo) AS src ON t.ShipmentNo = src.ShipmentNo WHEN MATCHED THEN UPDATE SET Quantity = @quantity WHEN NOT MATCHED THEN INSERT (ShipmentNo, ItemId, Quantity) VALUES (@no, @itemId, @quantity) OUTPUT $action AS MergeAction, INSERTED.ShipmentNo;")]
        public static partial Task<Merged?> Merge(ISqlSession s, string no, int itemId, int quantity, CancellationToken ct);

        [Sql("UPDATE dbo.Shipment SET Quantity = Quantity + 1 OUTPUT INSERTED.Quantity * 2 AS Doubled WHERE ShipmentNo = @no")]
        public static partial Task<int?> Expression(ISqlSession s, string no, CancellationToken ct);

        [SqlReader]
        public static partial Task<IReadOnlyList<IdCode>> ReadAll(System.Data.Common.DbCommand command, CancellationToken ct);

        [SqlReader]
        public static partial Task<int> ReadCount(Microsoft.Data.SqlClient.SqlCommand command, CancellationToken ct);
        """;

    [Fact]
    public void OUTPUT_goes_through_a_table_variable_so_tables_with_triggers_work()
    {
        var run = Run(Members);

        Clean(run);
        var cas = Source(run, " CompareAndSet(");
        cas.Should().Contain("DECLARE @__oam_output TABLE ([RV] binary(8) NOT NULL);");
        cas.Should().Contain("OUTPUT INSERTED.RV INTO @__oam_output WHERE ShipmentNo = @no AND RV = @rv;");
        cas.Should().Contain("SELECT [RV] FROM @__oam_output;");
        var merge = Source(run, " Merge(");
        merge.Should().Contain("DECLARE @__oam_output TABLE ([MergeAction] nvarchar(10) NOT NULL, [ShipmentNo] nvarchar(16) NOT NULL);", "varchar passes through as nvarchar, whatever its collation; no DELETE action, so INSERTED is never NULL");
    }

    [Fact]
    public void A_MERGE_with_a_DELETE_action_has_nullable_INSERTED_columns()
    {
        var run = Run("""
            [Sql("MERGE dbo.Shipment AS t USING (SELECT @no AS ShipmentNo) AS src ON t.ShipmentNo = src.ShipmentNo WHEN MATCHED THEN DELETE OUTPUT $action AS MergeAction, INSERTED.ShipmentNo;")]
            public static partial Task<Merged?> M(ISqlSession s, [SqlParam("varchar(16)")] string no, CancellationToken ct);
            """);

        run.Ids().Should().Equal("OMSQL012");
        run.GeneratorDiagnostics.Single().GetMessage(System.Globalization.CultureInfo.InvariantCulture).Should().Contain("ShipmentNo");
    }

    [Fact]
    public void The_rewritten_SQL_parses_and_is_what_the_registry_records()
    {
        var run = Run(Members);

        var entries = run.Output.Assembly.GetAttributes().Where(a => a.AttributeClass?.Name == "SqlQueryAttribute").ToList();
        foreach (var name in new[] { "Probe.Q.CompareAndSet", "Probe.Q.Merge" })
        {
            var sql = (string)entries.Single(a => (string)a.ConstructorArguments[0].Value! == name).ConstructorArguments[1].Value!;
            sql.Should().Contain("INTO @__oam_output");
            new TSql160Parser(true).Parse(new StringReader(sql), out var errors);
            errors.Should().BeEmpty(sql);
        }
    }

    [Fact]
    public void OUTPUT_of_an_expression_of_unknown_type_is_sent_as_written()
    {
        var run = Run(Members);

        Source(run, " Expression(").Should().NotContain("@__oam_output");
    }

    [Fact]
    public void Readers_map_a_callers_command_by_member_name_and_have_no_registry_entry()
    {
        var run = Run(Members);

        Clean(run);
        var reader = Source(run, " ReadAll(");
        reader.Should().Contain("var __command = command;");
        reader.Should().Contain("new string[] { @\"Id\", @\"Code\" }");
        reader.Should().NotContain("SqlQueryAttribute");
        Source(run, " ReadCount(").Should().Contain("QueryFirstOrDefaultAsync<int>(");
    }

    [Fact]
    public void A_shape_error_still_gets_a_throwing_body()
    {
        var run = Run("""[Sql("SELECT ItemId FROM dbo.Item;")] public static partial Task<IReadOnlyList<int>> M(ISqlSession s);""");

        run.Ids().Should().Equal("OMSQL002");
        run.CompilationErrors.Where(d => !d.Id.StartsWith("OMSQL", StringComparison.Ordinal)).Should().BeEmpty();
        run.GeneratedSources.Single().Should().Contain("throw new global::System.InvalidOperationException(");
    }

    [Fact]
    public void Instance_methods_of_non_static_partial_classes_work()
    {
        var source = GeneratorHarness.Usings + """

            namespace Probe;

            public partial class ItemRepository
            {
                [Sql("SELECT Sku FROM dbo.Item WHERE ItemId = @id;")]
                public partial Task<string?> SkuAsync(ISqlSession session, int id, CancellationToken ct);

                [Sql("DELETE FROM dbo.Item WHERE ItemId = @id;")]
                internal virtual partial Task DeleteAsync(ISqlSession session, int id, CancellationToken ct);
            }
            """;

        var run = GeneratorHarness.Run(GeneratorHarness.Metadata, source);

        Clean(run);
        run.GeneratedSources.Should().Contain(s => s.Contains("internal virtual partial global::System.Threading.Tasks.Task DeleteAsync(", StringComparison.Ordinal));
    }

    [Fact]
    public void Raw_and_verbatim_literals_are_literals()
    {
        var run = Run(""""""
            [Sql(@"SELECT ItemId FROM dbo.Item;")]
            public static partial Task<IReadOnlyList<int>> Verbatim(ISqlSession s, CancellationToken ct);

            [Sql("""
                SELECT ItemId
                FROM dbo.Item;
                """)]
            public static partial Task<IReadOnlyList<int>> Raw(ISqlSession s, CancellationToken ct);
            """""");

        Clean(run);
    }

    [Fact]
    public void Editing_one_literal_regenerates_only_that_method()
    {
        var source = Wrap(Members);
        var first = GeneratorHarness.Run(GeneratorHarness.Metadata, source);
        var edited = first.Input.ReplaceSyntaxTree(
            first.Input.SyntaxTrees.Last(),
            CSharpSyntaxTree.ParseText(source.Replace("WHERE Sku = @sku;", "WHERE Sku = @sku ORDER BY ItemId;", StringComparison.Ordinal), new CSharpParseOptions(LanguageVersion.Latest), path: "Source1.cs"));

        var result = first.Driver.RunGenerators(edited).GetRunResult().Results.Single();

        // Every method after the edit moved (new locations), but only the edited SQL is bound again
        // (four [Sql] methods; the two [SqlReader]s have no SQL to bind).
        var binds = result.TrackedSteps["SqlBind"].SelectMany(s => s.Outputs).Select(o => o.Reason).ToList();
        binds.Should().HaveCount(4);
        binds.Count(r => r is IncrementalStepRunReason.Modified or IncrementalStepRunReason.New).Should().Be(1);
        binds.Count(r => r is IncrementalStepRunReason.Cached or IncrementalStepRunReason.Unchanged).Should().Be(3);
    }

    [Fact]
    public void Editing_one_file_does_not_re_emit_queries_in_another_file()
    {
        var fileA = GeneratorHarness.Usings + """

            namespace Probe;

            public static partial class QA
            {
                [Sql("SELECT Sku FROM dbo.Item WHERE ItemId = @id;")]
                public static partial Task<string?> A(ISqlSession s, int id, CancellationToken ct);
            }
            """;
        var fileB = GeneratorHarness.Usings + """

            namespace Probe;

            public static partial class QB
            {
                [Sql("SELECT COUNT(*) FROM dbo.Item;")]
                public static partial Task<int> B(ISqlSession s, CancellationToken ct);
            }
            """;
        var first = GeneratorHarness.Run(GeneratorHarness.Metadata, fileA, fileB);
        var edited = first.Input.ReplaceSyntaxTree(
            first.Input.SyntaxTrees.ElementAt(1),
            CSharpSyntaxTree.ParseText(fileA.Replace("WHERE ItemId = @id;", "WHERE ItemId >= @id;", StringComparison.Ordinal), new CSharpParseOptions(LanguageVersion.Latest), path: "Source1.cs"));

        var result = first.Driver.RunGenerators(edited).GetRunResult().Results.Single();

        var outputs = result.TrackedOutputSteps.SelectMany(s => s.Value).SelectMany(s => s.Outputs).Select(o => o.Reason).ToList();
        outputs.Should().Contain(IncrementalStepRunReason.Cached);
        outputs.Count(r => r == IncrementalStepRunReason.Modified).Should().Be(1);
    }

    [Fact]
    public void SqlIgnore_on_positional_record_parameters_is_honored()
    {
        var source = GeneratorHarness.Usings + """

            namespace Probe;

            public sealed record TaggedItem(int ItemId, string Sku, [SqlIgnore] string Extra = "default");

            public static partial class Q
            {
                [Sql("SELECT ItemId, Sku FROM dbo.Item WHERE ItemId = @id;")]
                public static partial Task<TaggedItem?> Find(ISqlSession s, int id, CancellationToken ct);
            }
            """;

        var run = GeneratorHarness.Run(GeneratorHarness.Metadata, source);

        Clean(run);
        var generated = run.GeneratedSources.Single();
        generated.Should().Contain("new global::Probe.TaggedItem(ItemId: __reader.GetInt32(0), Sku: __reader.GetString(1))");
    }

    [Fact]
    public void Enum_columns_with_known_integer_store_types_read_without_boxing()
    {
        var source = GeneratorHarness.Usings + """

            namespace Probe;

            public enum ItemKind { Normal = 1, Special = 2 }

            public sealed record EnumRow(ItemKind ItemId);

            public static partial class Q
            {
                [Sql("SELECT ItemId FROM dbo.Item;")]
                public static partial Task<IReadOnlyList<EnumRow>> Kinds(ISqlSession s, CancellationToken ct);
            }
            """;

        var run = GeneratorHarness.Run(GeneratorHarness.Metadata, source);

        Clean(run);
        var generated = run.GeneratedSources.Single();
        generated.Should().Contain("(global::Probe.ItemKind)__reader.GetInt32(0)").And.NotContain("Convert.ToInt64");
    }

    [Fact]
    public void The_mapper_and_SQL_generators_build_together_without_clashes()
    {
        var source = Wrap(Members) + """

            public sealed class CodeDto
            {
                public int Id { get; set; }
                public string Code { get; set; } = "";
            }

            public sealed class Mapping : OpenAutoMapper.Profile
            {
                public Mapping() => CreateMap<IdCode, CodeDto>();
            }
            """;
        var compilation = GeneratorHarness.CreateCompilation([GeneratorHarness.Metadata, source], []);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            new OpenAutoMapper.Generator.OpenAutoMapperGenerator().AsSourceGenerator(),
            new SqlServerGenerator().AsSourceGenerator());

        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);

        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        var results = driver.GetRunResult().Results;
        results.Should().HaveCount(2).And.OnlyContain(r => r.GeneratedSources.Length > 0);
        var hints = results.SelectMany(r => r.GeneratedSources.Select(s => s.HintName)).ToList();
        hints.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public Task Snapshot_of_a_row_query() => Verifier.Verify(Source(Run(Members), " Row("), extension: "cs").UseDirectory("Snapshots");

    [Fact]
    public Task Snapshot_of_a_compare_and_set() => Verifier.Verify(Source(Run(Members), " CompareAndSet("), extension: "cs").UseDirectory("Snapshots");

    [Fact]
    public Task Snapshot_of_a_reader() => Verifier.Verify(Source(Run(Members), " ReadAll("), extension: "cs").UseDirectory("Snapshots");

    private static string Wrap(string members) => GeneratorHarness.Usings + $$"""

        namespace Probe;

        public sealed class IdCode
        {
            public int Id { get; set; }
            public string Code { get; set; } = "";
        }

        public sealed class Merged
        {
            public string MergeAction { get; set; } = "";
            public string ShipmentNo { get; set; } = "";
        }

        public static partial class Q
        {
            {{members}}
        }
        """;

    private static GeneratorRun Run(string members) => GeneratorHarness.Run(GeneratorHarness.Metadata, Wrap(members));

    private static string Source(GeneratorRun run, string method) => run.GeneratedSources.Single(s => s.Contains(method, StringComparison.Ordinal));

    private static void Clean(GeneratorRun run)
    {
        run.GeneratorDiagnostics.Should().BeEmpty();
        run.CompilationErrors.Should().BeEmpty();
        run.GeneratedCodeWarnings.Should().BeEmpty();
    }
}
