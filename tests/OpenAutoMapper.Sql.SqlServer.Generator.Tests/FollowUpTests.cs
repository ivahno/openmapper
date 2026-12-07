using System.Collections.Immutable;
using System.Linq;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Xunit;

namespace OpenAutoMapper.Sql.SqlServer.Generator.Tests;

/// <summary>Row counts, nullable-oblivious consumers, LIKE on fixed-length columns, the registry format.</summary>
public sealed class FollowUpTests
{
    [Fact]
    public void Nullable_disabled_consumers_get_code_without_warnings()
    {
        var source = """
            using System;
            using System.Collections.Generic;
            using System.Threading;
            using System.Threading.Tasks;
            using OpenAutoMapper.Sql;

            namespace Legacy;

            public class ItemRow
            {
                public int ItemId { get; set; }
                public string Sku { get; set; }
                public string Name { get; set; }
                public DateOnly? ShippedOn { get; set; }
            }

            public static partial class Q
            {
                [Sql("SELECT ItemId, Sku, Name, ShippedOn FROM dbo.Item WHERE Sku = @sku;")]
                public static partial Task<ItemRow> BySku(ISqlSession s, string sku, CancellationToken ct);

                [Sql("SELECT ItemId, Sku, Name, ShippedOn FROM dbo.Item WHERE Name LIKE @name;")]
                public static partial Task<IReadOnlyList<ItemRow>> ByName(ISqlSession s, string name, CancellationToken ct);

                [Sql("SELECT Name FROM dbo.Item WHERE ItemId = @id;")]
                public static partial Task<string> NameOf(ISqlSession s, int id, CancellationToken ct);

                [Sql("UPDATE dbo.Item SET Name = @name WHERE ItemId = @id;")]
                public static partial Task<int> Rename(ISqlSession s, int id, string name, CancellationToken ct);
            }
            """;

        var run = GeneratorHarness.Run([GeneratorHarness.Metadata, source], [], NullableContextOptions.Disable);

        run.GeneratorDiagnostics.Should().BeEmpty();
        run.CompilationErrors.Should().BeEmpty();
        run.GeneratedCodeWarnings.Should().BeEmpty();
        run.GeneratedSources.Should().OnlyContain(s => s.Contains("#nullable disable", System.StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("UPDATE dbo.Item SET Name = @name WHERE ItemId = @id; PRINT 'done';")]
    [InlineData("IF @id > 0 UPDATE dbo.Item SET Name = @name WHERE ItemId = @id;")]
    [InlineData("BEGIN TRY UPDATE dbo.Item SET Name = @name WHERE ItemId = @id; END TRY BEGIN CATCH THROW; END CATCH")]
    [InlineData("UPDATE dbo.Item SET Name = @name WHERE ItemId = @id; SET NOCOUNT OFF;")]
    public void A_row_count_needs_the_data_modification_to_run_last(string sql)
    {
        var run = Run($$"""
            [Sql("{{sql}}")]
            public static partial Task<int> M(ISqlSession s, int id, string? name, CancellationToken ct);
            """);

        run.Ids().Should().Equal("OMSQL002");
        run.GeneratorDiagnostics.Single().GetMessage(System.Globalization.CultureInfo.InvariantCulture).Should().Contain("row count");
    }

    [Theory]
    [InlineData("SET NOCOUNT ON; UPDATE dbo.Item SET Name = @name WHERE ItemId = @id;")]
    [InlineData("IF @id > 0 UPDATE dbo.Item SET Name = @name WHERE ItemId = @id; ELSE BEGIN SET NOCOUNT ON; DELETE FROM dbo.Item WHERE Name = @name; END")]
    public void A_row_count_is_allowed_when_every_last_statement_modifies_data(string sql)
    {
        var run = Run($$"""
            [Sql("{{sql}}")]
            public static partial Task<int> M(ISqlSession s, int id, string? name, CancellationToken ct);
            """);

        Clean(run);
        run.GeneratedSources.Single().Should().Contain("SELECT @@ROWCOUNT;").And.Contain("SqlExecution.ScalarAsync<int>(");
    }

    [Fact]
    public void GO_is_rejected()
    {
        var run = Run("""
            [Sql("UPDATE dbo.Item SET Name = @name WHERE ItemId = @id\nGO\nDELETE FROM dbo.Item WHERE ItemId = @id")]
            public static partial Task M(ISqlSession s, int id, string? name, CancellationToken ct);
            """);

        run.Ids().Should().Equal("OMSQL001");
    }

    [Fact]
    public void Update_of_a_schema_qualified_table_joined_in_FROM_is_not_ambiguous()
    {
        var run = Run("""
            [Sql("UPDATE dbo.Item SET Name = @name FROM dbo.Item JOIN dbo.Warehouse AS w ON w.WarehouseCode = Item.WarehouseCode WHERE Sku = @sku AND w.[Display Name] = @warehouse;")]
            public static partial Task<int> M(ISqlSession s, string? name, string sku, string warehouse, CancellationToken ct);
            """);

        Clean(run);
    }

    [Fact]
    public void LIKE_on_a_char_column_takes_a_variable_length_pattern()
    {
        var run = Run("""
            [Sql("SELECT WarehouseCode FROM dbo.Warehouse WHERE [Region.Code] LIKE @pattern;")]
            public static partial Task<IReadOnlyList<string>> M(ISqlSession s, string pattern, CancellationToken ct);
            """);

        Clean(run);
        run.GeneratedSources.Single().Should().Contain("(\"@pattern\", global::System.Data.SqlDbType.VarChar) { Size = global::OpenAutoMapper.Sql.SqlServer.SqlServerParameters.SizeFor(pattern, 3, -1)");
    }

    [Fact]
    public void Try_blocks_table_variables_unions_and_insert_select_bind()
    {
        var run = Run("""
            [Sql("BEGIN TRY SELECT Sku FROM dbo.Item WHERE ItemId = @id; END TRY BEGIN CATCH THROW; END CATCH")]
            public static partial Task<string?> InTry(ISqlSession s, int id, CancellationToken ct);

            [Sql("DECLARE @t TABLE (Id int NOT NULL, Code varchar(20) NOT NULL); INSERT INTO @t (Id, Code) SELECT ItemId, Sku FROM dbo.Item WHERE Price > @min; SELECT Id, Code FROM @t;")]
            public static partial Task<IReadOnlyList<IdCode>> ViaTableVariable(ISqlSession s, decimal min, CancellationToken ct);

            [Sql("SELECT Sku AS Code FROM dbo.Item WHERE ItemId = @a UNION ALL SELECT ShipmentNo FROM dbo.Shipment WHERE ItemId = @b;")]
            public static partial Task<IReadOnlyList<string>> Union(ISqlSession s, int a, int b, CancellationToken ct);

            [Sql("INSERT INTO dbo.Shipment (ShipmentNo, ItemId, Quantity) SELECT @no, ItemId, @quantity FROM dbo.Item WHERE Sku = @sku;")]
            public static partial Task<int> InsertSelect(ISqlSession s, string no, int quantity, string sku, CancellationToken ct);

            [Sql("SELECT i.ItemId AS Id, i.Sku AS Code FROM dbo.Item AS i JOIN @ids AS x ON x.Value = i.ItemId;")]
            public static partial Task<IReadOnlyList<IdCode>> InlineTvp(ISqlSession s, [SqlParam("dbo.IntList", IsTableType = true)] IEnumerable<int> ids, CancellationToken ct);
            """);

        Clean(run);
        var all = string.Join("\n", run.GeneratedSources);
        all.Should().Contain("new global::Probe.IdCode { Id = __reader.GetInt32(0), Code = __reader.GetString(1) }");
        all.Should().Contain("(\"@no\", global::System.Data.SqlDbType.VarChar) { Size = global::OpenAutoMapper.Sql.SqlServer.SqlServerParameters.SizeFor(no, 16, -1)");
        all.Should().Contain("(\"@quantity\", global::System.Data.SqlDbType.Int)");
        all.Should().Contain("StructuredInts(\"@ids\", \"dbo.IntList\"");
    }

    [Fact]
    public void The_registry_records_every_field_in_arrays()
    {
        var run = Run("""
            [Sql("SELECT i.Sku, w.[Display Name] AS WarehouseName FROM dbo.Item AS i LEFT JOIN dbo.Warehouse AS w ON w.WarehouseCode = i.WarehouseCode WHERE i.ItemId = @id;")]
            public static partial Task<Placed?> Row(ISqlSession s, int id, CancellationToken ct);

            [Sql("SELECT COUNT(*) FROM dbo.Item WHERE Sku = @sku;")]
            public static partial Task<int> Scalar(ISqlSession s, string sku, CancellationToken ct);

            [Sql("EXEC dbo.ItemsByIds @ids;")]
            public static partial Task<IReadOnlyList<IdCode>> Proc(ISqlSession s, [SqlParam("dbo.IntList", IsTableType = true)] IEnumerable<int> ids, CancellationToken ct);
            """);

        Clean(run);
        var entries = run.Output.Assembly.GetAttributes()
            .Where(a => a.AttributeClass?.Name == "SqlQueryAttribute")
            .ToDictionary(a => (string)a.ConstructorArguments[0].Value!, a => a.NamedArguments.ToDictionary(n => n.Key, n => n.Value));

        var row = entries["Probe.Q.Row"];
        Strings(row["ParameterNames"]).Should().Equal("@id");
        Strings(row["ParameterTypes"]).Should().Equal("int");
        row["Returns"].Value.Should().Be("row");
        Strings(row["ColumnNames"]).Should().Equal("Sku", "WarehouseName");
        Strings(row["ColumnTypes"]).Should().Equal("varchar(20)", "nvarchar(100)");
        Strings(row["ColumnTargets"]).Should().Equal("String", "String?");

        var scalar = entries["Probe.Q.Scalar"];
        scalar["Returns"].Value.Should().Be("scalar");
        Strings(scalar["ColumnNames"]).Should().Equal("");
        Strings(scalar["ColumnTypes"]).Should().Equal("");
        Strings(scalar["ColumnTargets"]).Should().Equal("Int32");

        var proc = entries["Probe.Q.Proc"];
        proc["ParameterIsTable"].Values.Select(v => (bool)v.Value!).Should().Equal(true);
        Strings(proc["ParameterTypes"]).Should().Equal("dbo.IntList");
        Strings(proc["ColumnNames"]).Should().Equal("Id", "Code");
        Strings(proc["ColumnTypes"]).Should().Equal("", "");
    }

    private static string[] Strings(TypedConstant array) => array.Values.Select(v => (string)v.Value!).ToArray();

    private static GeneratorRun Run(string members) => GeneratorHarness.Run(GeneratorHarness.Metadata, GeneratorHarness.Usings + $$"""

        namespace Probe;

        public sealed class IdCode
        {
            public int Id { get; set; }
            public string Code { get; set; } = "";
        }

        public sealed record Placed(string Sku, string? WarehouseName);

        public static partial class Q
        {
            {{members}}
        }
        """);

    private static void Clean(GeneratorRun run)
    {
        run.GeneratorDiagnostics.Should().BeEmpty();
        run.CompilationErrors.Should().BeEmpty();
        run.GeneratedCodeWarnings.Should().BeEmpty();
    }
}
