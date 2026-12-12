using System;
using System.Globalization;
using System.Linq;
using FluentAssertions;
using Xunit;

namespace OpenAutoMapper.Sql.SqlServer.Generator.Tests;

/// <summary>
/// Lists without a table type (1.4.0 S5): sent as one JSON array and read through OPENJSON(@p) WITH (…), whose paths
/// and types the generator checks against the list's items and the columns they meet. What 1.3.1 accepted is unchanged.
/// </summary>
public sealed class CollectionParameterTests
{
    private const string Rows = """

        namespace Probe;

        public sealed record NewShipment(string ShipmentNo, int ItemId, int Quantity);
        public sealed class Stamped { public int Id { get; set; } public DateTime At { get; set; } public DateTime At2 { get; set; } }
        public sealed class WithFlag { public string Sku { get; set; } = ""; public bool IsActive { get; set; } }
        public sealed class Partly { public string Sku { get; set; } = ""; [SqlIgnore] public string Note { get; set; } = ""; public int ItemId { get; set; } }
        """;

    private const string StampTable = """
        [assembly: SqlColumn("dbo", "Stamp", "Id", "int", IsKey = true)]
        [assembly: SqlColumn("dbo", "Stamp", "At", "datetime")]
        [assembly: SqlColumn("dbo", "Stamp", "At2", "datetime2(7)")]
        [assembly: SqlColumn("dbo", "Stamp", "Ref", "uniqueidentifier", IsNullable = true)]
        """;

    private static GeneratorRun Run(string members) => GeneratorHarness.Run(
        GeneratorHarness.Metadata + "\n" + StampTable,
        GeneratorHarness.Usings + Rows + "\npublic static partial class Q\n{\n" + members + "\n}\n");

    private static string[] Messages(GeneratorRun run) =>
        run.GeneratorDiagnostics.Select(d => d.Id + " " + d.GetMessage(CultureInfo.InvariantCulture)).ToArray();

    private static void Clean(GeneratorRun run)
    {
        Messages(run).Should().BeEmpty();
        run.CompilationErrors.Should().BeEmpty();
        run.GeneratedCodeWarnings.Should().BeEmpty();
    }

    [Fact]
    public void A_string_read_through_OPENJSON_and_a_table_valued_parameter_are_unchanged()
    {
        var json = Run("""
            [Sql("SELECT i.ItemId FROM dbo.Item AS i JOIN OPENJSON(@json) WITH (Sku nvarchar(20) '$.Sku') AS j ON j.Sku = i.Sku;")]
            public static partial Task<IReadOnlyList<int>> M(ISqlSession s, [SqlParam("nvarchar(max)")] string json, CancellationToken ct);
            """);
        Clean(json);
        json.GeneratedSources.Single().Should().Contain("new global::Microsoft.Data.SqlClient.SqlParameter(\"@json\", global::System.Data.SqlDbType.NVarChar) { Size = -1, Value = (object?)json ?? global::System.DBNull.Value }",
            "a string parameter isn't a list: its WITH types aren't checked, as in 1.3.1");

        var tvp = Run("""
            [Sql("SELECT i.ItemId FROM dbo.Item AS i JOIN @ids AS x ON x.Value = i.ItemId;")]
            public static partial Task<IReadOnlyList<int>> M(ISqlSession s, [SqlParam("dbo.IntList", IsTableType = true)] IEnumerable<int> ids, CancellationToken ct);
            """);
        Clean(tvp);
        tvp.GeneratedSources.Single().Should().Contain("SqlServerParameters.StructuredInts(\"@ids\", \"dbo.IntList\", ids)");
    }

    [Theory]
    [InlineData("IReadOnlyList<string>", "varchar(8000)", "Sku", "__w.WriteStringValue(__v);")]
    [InlineData("IEnumerable<int>", "int", "ItemId", "__w.WriteNumberValue(__v);")]
    [InlineData("int[]", "int", "ItemId", "__w.WriteNumberValue(__v);")]
    [InlineData("List<decimal>", "decimal(12, 2)", "Price", "__w.WriteNumberValue(__v);")]
    [InlineData("IReadOnlyList<DateTime>", "datetime2(7)", "CreatedAt", "global::OpenAutoMapper.Sql.SqlJson.WriteDateTime(__w, __v, false);")]
    [InlineData("IReadOnlyList<DateOnly?>", "date", "ShippedOn", "global::OpenAutoMapper.Sql.SqlJson.WriteDateOnly(__w, __x);")]
    public void A_list_of_values_is_one_JSON_array_read_with_one_dollar_column(string type, string withType, string column, string write)
    {
        var run = Run($$"""
            [Sql("SELECT ItemId FROM dbo.Item WHERE {{column}} IN (SELECT value FROM OPENJSON(@values) WITH (value {{withType}} '$'));")]
            public static partial Task<IReadOnlyList<int>> M(ISqlSession s, {{type}} values, CancellationToken ct);
            """);
        Clean(run);
        run.GeneratedSources.Single().Should()
            .Contain("global::OpenAutoMapper.Sql.SqlServer.SqlServerParameters.Json(\"@values\", global::OpenAutoMapper.Sql.SqlJson.Array(values, static (__w, __v) => {")
            .And.Contain(write)
            .And.Contain("[assembly: global::OpenAutoMapper.Sql.SqlQueryAttribute(", "the registry lists it as nvarchar(max)").And.Contain("@\"nvarchar(max)\"");
    }

    [Fact]
    public void Longs_and_guids_too()
    {
        Clean(Run("""
            [Sql("SELECT value FROM OPENJSON(@ids) WITH (value bigint '$');")]
            public static partial Task<IReadOnlyList<long>> L(ISqlSession s, IReadOnlyList<long> ids, CancellationToken ct);
            [Sql("SELECT Id FROM dbo.Stamp WHERE Ref IN (SELECT value FROM OPENJSON(@ids) WITH (value uniqueidentifier '$'));")]
            public static partial Task<IReadOnlyList<int>> G(ISqlSession s, Guid[] ids, CancellationToken ct);
            """));
    }

    [Fact]
    public void A_WITH_type_that_isnt_the_columns_is_OMSQL017_with_its_own_advice()
    {
        var run = Run("""
            [Sql("SELECT ItemId FROM dbo.Item WHERE Sku IN (SELECT value FROM OPENJSON(@skus) WITH (value nvarchar(4000) '$'));")]
            public static partial Task<IReadOnlyList<int>> M(ISqlSession s, IReadOnlyList<string> skus, CancellationToken ct);
            """);
        Messages(run).Should().Equal("OMSQL017 Column 'value' of OPENJSON(@skus) in the SQL of 'Probe.Q.M' is nvarchar(4000) but meets a varchar(20) column; declare it varchar(8000) in the WITH clause, longer than the column's, so a longer value fails or doesn't match instead of being cut to fit");
    }

    [Fact]
    public void A_list_of_rows_inserts_in_one_statement_and_its_paths_and_types_are_checked()
    {
        const string insert = "INSERT INTO dbo.Shipment (ShipmentNo, ItemId, Quantity) SELECT j.ShipmentNo, j.ItemId, j.Quantity FROM OPENJSON(@rows) WITH (ShipmentNo varchar(8000) '$.ShipmentNo', ItemId int '$.ItemId', Quantity int '$.Quantity') AS j;";
        var run = Run($$"""
            [Sql("{{insert}}")]
            public static partial Task<int> M(ISqlSession s, IReadOnlyList<NewShipment> rows, CancellationToken ct);
            """);
        Clean(run);
        run.GeneratedSources.Single().Should().Contain(
            "static (__w, __r) => { if (__r is null) { throw global::OpenAutoMapper.Sql.SqlJson.NullRow(\"rows\"); } __w.WriteStartObject(); "
            + "__w.WritePropertyName(@\"ShipmentNo\"); __w.WriteStringValue(__r.ShipmentNo); __w.WritePropertyName(@\"ItemId\"); __w.WriteNumberValue(__r.ItemId); "
            + "__w.WritePropertyName(@\"Quantity\"); __w.WriteNumberValue(__r.Quantity); __w.WriteEndObject(); }");

        var wrongType = Run($$"""
            [Sql("{{insert.Replace("ShipmentNo varchar(8000)", "ShipmentNo nvarchar(4000)", StringComparison.Ordinal)}}")]
            public static partial Task<int> M(ISqlSession s, IReadOnlyList<NewShipment> rows, CancellationToken ct);
            """);
        Messages(wrongType).Should().Equal("OMSQL017 Column 'ShipmentNo' of OPENJSON(@rows) in the SQL of 'Probe.Q.M' is nvarchar(4000) but meets a varchar(16) column; declare it varchar(8000) in the WITH clause, longer than the column's, so a longer value fails or doesn't match instead of being cut to fit");

        var wrongCase = Run($$"""
            [Sql("{{insert.Replace("'$.ItemId'", "'$.itemId'", StringComparison.Ordinal)}}")]
            public static partial Task<int> M(ISqlSession s, IReadOnlyList<NewShipment> rows, CancellationToken ct);
            """);
        Messages(wrongCase).Should().Contain("OMSQL027 List parameter 'rows' of 'Probe.Q.M' is a list of Probe.NewShipment, which has no member that path '$.itemId' of WITH column 'ItemId' names (paths are case-sensitive: '$.<Member>')")
            .And.Contain("OMSQL027 List parameter 'rows' of 'Probe.Q.M' has member 'Probe.NewShipment.ItemId' that no OPENJSON(@rows) WITH column reads; read it or mark it [SqlIgnore]");
    }

    [Fact]
    public void Updates_and_merges_check_the_columns_they_assign_and_compare()
    {
        var update = Run("""
            [Sql("UPDATE i SET Sku = j.Sku FROM dbo.Item AS i JOIN OPENJSON(@rows) WITH (ItemId int '$.ItemId', Sku nvarchar(4000) '$.Sku') AS j ON j.ItemId = i.ItemId;")]
            public static partial Task<int> M(ISqlSession s, IReadOnlyList<Partly> rows, CancellationToken ct);
            """);
        Messages(update).Should().Equal("OMSQL017 Column 'Sku' of OPENJSON(@rows) in the SQL of 'Probe.Q.M' is nvarchar(4000) but meets a varchar(20) column; declare it varchar(8000) in the WITH clause, longer than the column's, so a longer value fails or doesn't match instead of being cut to fit");

        Clean(Run("""
            [Sql("MERGE dbo.Shipment AS t USING OPENJSON(@rows) WITH (ShipmentNo varchar(8000) '$.ShipmentNo', ItemId int '$.ItemId', Quantity int '$.Quantity') AS src ON t.ShipmentNo = src.ShipmentNo WHEN MATCHED THEN UPDATE SET Quantity = src.Quantity WHEN NOT MATCHED THEN INSERT (ShipmentNo, ItemId, Quantity) VALUES (src.ShipmentNo, src.ItemId, src.Quantity);")]
            public static partial Task<int> M(ISqlSession s, IReadOnlyList<NewShipment> rows, CancellationToken ct);
            """));
    }

    [Fact]
    public void A_DateTime_read_as_datetime_is_written_to_the_millisecond()
    {
        var run = Run("""
            [Sql("INSERT INTO dbo.Stamp (Id, At, At2) SELECT j.Id, j.At, j.At2 FROM OPENJSON(@rows) WITH (Id int '$.Id', At datetime '$.At', At2 datetime2(7) '$.At2') AS j;")]
            public static partial Task<int> M(ISqlSession s, IReadOnlyList<Stamped> rows, CancellationToken ct);
            """);
        Clean(run);
        run.GeneratedSources.Single().Should().Contain("WriteDateTime(__w, __r.At, true);").And.Contain("WriteDateTime(__w, __r.At2, false);");
    }

    [Theory]
    [InlineData("SELECT ItemId FROM dbo.Item WHERE ItemId IN (SELECT value FROM OPENJSON(@ids) WITH (value int '$')) OR @ids IS NULL;", "is sent as one JSON array, so the SQL must read it with OPENJSON(@ids) WITH (…) and use it nowhere else")]
    [InlineData("SELECT ItemId FROM dbo.Item WHERE ItemId IN (SELECT value FROM OPENJSON(@ids));", "is read by OPENJSON(@ids) without a WITH clause, which returns the JSON's text; declare its columns and their types with WITH (…)")]
    [InlineData("SELECT ItemId FROM dbo.Item WHERE ItemId IN (SELECT value FROM OPENJSON(@ids) WITH (value int));", "is a list of values, which OPENJSON(@ids) WITH (…) reads as one column whose path is '$'")]
    [InlineData("SELECT ItemId FROM dbo.Item WHERE ItemId IN (SELECT value FROM OPENJSON(@ids) WITH (value varchar(10) '$'));", "has values of type int, which WITH column 'value' varchar(10) doesn't hold")]
    [InlineData("SELECT i.ItemId FROM dbo.Item AS i JOIN @ids AS x ON x.Value = i.ItemId;", "is read as a table: a list without a table type is sent as one JSON array, which the SQL reads with OPENJSON(@ids) WITH (…); for a table-valued parameter add [SqlParam(\"<table type>\", IsTableType = true)]")]
    public void Any_other_use_is_OMSQL027(string sql, string reason)
    {
        var run = Run($$"""
            [Sql("{{sql.Replace("\"", "\\\"", StringComparison.Ordinal)}}")]
            public static partial Task<IReadOnlyList<int>> M(ISqlSession s, IReadOnlyList<int> ids, CancellationToken ct);
            """);
        Messages(run).Should().Contain("OMSQL027 List parameter 'ids' of 'Probe.Q.M' " + reason);
        run.GeneratedSources.Single().Should().Contain("has build errors");
    }

    [Fact]
    public void A_row_member_of_another_type_is_OMSQL015_and_SqlIgnore_leaves_one_out()
    {
        var flag = Run("""
            [Sql("SELECT ItemId FROM dbo.Item WHERE Sku IN (SELECT j.Sku FROM OPENJSON(@rows) WITH (Sku varchar(20) '$.Sku') AS j);")]
            public static partial Task<IReadOnlyList<int>> M(ISqlSession s, IReadOnlyList<WithFlag> rows, CancellationToken ct);
            """);
        Messages(flag).Should().Equal("OMSQL015 Parameter 'rows' of 'Probe.Q.M' has an unsupported type: member 'IsActive' of 'WithFlag' is bool; a row sent as JSON holds string, int, long, decimal, Guid, DateTime and DateOnly members (mark others [SqlIgnore])");

        var partly = Run("""
            [Sql("SELECT i.ItemId FROM dbo.Item AS i JOIN OPENJSON(@rows) WITH (Sku varchar(8000) '$.Sku', ItemId int '$.ItemId') AS j ON j.Sku = i.Sku AND j.ItemId = i.ItemId;")]
            public static partial Task<IReadOnlyList<int>> M(ISqlSession s, IReadOnlyList<Partly> rows, CancellationToken ct);
            """);
        Clean(partly);
        partly.GeneratedSources.Single().Should().NotContain("Note");
    }

    [Theory]
    [InlineData("varchar(20)", "OMSQL027")]
    [InlineData("varchar(10)", "OMSQL027")]
    [InlineData("varchar(21)", "OMSQL027")]
    [InlineData("char(8000)", "OMSQL027")]
    [InlineData("nvarchar(4000)", "OMSQL017")]
    [InlineData("varchar(8000)", null)]
    [InlineData("varchar(max)", null)]
    public void A_string_WITH_column_is_as_long_as_its_kind_gets_so_nothing_is_cut_to_fit(string with, string? id)
    {
        var run = Run($$"""
            [Sql("SELECT ItemId FROM dbo.Item WHERE Sku IN (SELECT value FROM OPENJSON(@skus) WITH (value {{with}} '$'));")]
            public static partial Task<IReadOnlyList<int>> M(ISqlSession s, IReadOnlyList<string> skus, CancellationToken ct);
            """);
        if (id is null)
        {
            Clean(run);
        }
        else if (id == "OMSQL017")
        {
            Messages(run).Should().ContainSingle().Which.Should().StartWith("OMSQL017").And.Contain("declare it varchar(8000) in the WITH clause");
        }
        else
        {
            Messages(run).Should().ContainSingle().Which.Should().Be($"OMSQL027 List parameter 'skus' of 'Probe.Q.M' has WITH column 'value' of type {with}: OPENJSON cuts a longer value to fit without an error, so declare it varchar(8000) or nvarchar(4000) (max for a longer column)");
        }
    }

    [Fact]
    public void A_string_WITH_column_is_checked_where_the_binder_cant_see_what_it_meets()
    {
        // A CTE, an expression, LIKE and the result: the column is cut to its WITH length wherever it then goes.
        foreach (var sql in new[]
        {
            "WITH j AS (SELECT value FROM OPENJSON(@skus) WITH (value varchar(20) '$')) SELECT i.ItemId FROM dbo.Item AS i JOIN j ON j.value = i.Sku;",
            "SELECT i.ItemId FROM dbo.Item AS i JOIN OPENJSON(@skus) WITH (value varchar(20) '$') AS j ON i.Sku = LTRIM(j.value);",
            "SELECT i.ItemId FROM dbo.Item AS i JOIN OPENJSON(@skus) WITH (value varchar(20) '$') AS j ON i.Sku LIKE j.value;",
        })
        {
            var run = Run($$"""
                [Sql("{{sql}}")]
                public static partial Task<IReadOnlyList<int>> M(ISqlSession s, IReadOnlyList<string> skus, CancellationToken ct);
                """);
            Messages(run).Should().ContainSingle().Which.Should().StartWith("OMSQL027").And.Contain("of type varchar(20)", sql);
        }
    }

    [Fact]
    public void A_decimal_WITH_column_has_the_columns_precision_and_scale_and_a_type_the_member_cant_hold_says_so()
    {
        Messages(Run("""
            [Sql("SELECT ItemId FROM dbo.Item WHERE Price IN (SELECT value FROM OPENJSON(@prices) WITH (value decimal(12, 0) '$'));")]
            public static partial Task<IReadOnlyList<int>> M(ISqlSession s, IReadOnlyList<decimal> prices, CancellationToken ct);
            """)).Should().ContainSingle().Which.Should().Contain("declare it decimal(12,2) in the WITH clause");

        Messages(Run("""
            [Sql("SELECT ItemId FROM dbo.Item WHERE ItemId IN (SELECT value FROM OPENJSON(@ids) WITH (value int '$')) AND Price IN (SELECT value FROM OPENJSON(@ids) WITH (value int '$'));")]
            public static partial Task<IReadOnlyList<int>> M(ISqlSession s, IReadOnlyList<int> ids, CancellationToken ct);
            """)).Should().ContainSingle().Which.Should().Contain("has values of type int, which meet a decimal(12,2) column (WITH column 'value'); give the list a type that column holds");
    }

    [Fact]
    public void Each_OPENJSON_source_is_checked_on_its_own()
    {
        Clean(Run("""
            [Sql("SELECT i.ItemId FROM dbo.Item AS i JOIN OPENJSON(@rows) WITH (Sku varchar(8000) '$.Sku', ItemId int '$.ItemId') AS a ON a.Sku = i.Sku JOIN OPENJSON(@rows) WITH (Sku varchar(max) '$.Sku', ItemId int '$.ItemId') AS b ON b.ItemId = i.ItemId;")]
            public static partial Task<IReadOnlyList<int>> M(ISqlSession s, IReadOnlyList<Partly> rows, CancellationToken ct);
            """));
    }

    [Theory]
    [InlineData("SELECT ItemId FROM dbo.Item WHERE ItemId IN (SELECT value FROM OPENJSON(@ids, '$.items') WITH (value int '$'));", "is read by OPENJSON(@ids, <path>), but the list is one array at '$': drop the path")]
    [InlineData("SELECT ItemId FROM dbo.Item WHERE ItemId IN (SELECT value FROM OPENJSON(@ids, 'strict $') WITH (value int '$'));", null)]
    public void A_row_pattern_other_than_the_root_is_OMSQL027(string sql, string? reason)
    {
        var run = Run($$"""
            [Sql("{{sql}}")]
            public static partial Task<IReadOnlyList<int>> M(ISqlSession s, IReadOnlyList<int> ids, CancellationToken ct);
            """);
        if (reason is null)
        {
            Clean(run);
        }
        else
        {
            Messages(run).Should().Contain("OMSQL027 List parameter 'ids' of 'Probe.Q.M' " + reason);
        }
    }

    [Fact]
    public void SqlParam_without_IsTableType_on_a_list_is_OMSQL027()
    {
        Messages(Run("""
            [Sql("SELECT ItemId FROM dbo.Item WHERE ItemId IN (SELECT value FROM OPENJSON(@ids) WITH (value int '$'));")]
            public static partial Task<IReadOnlyList<int>> M(ISqlSession s, [SqlParam("nvarchar(max)")] IReadOnlyList<int> ids, CancellationToken ct);
            """)).Should().ContainSingle().Which.Should().Contain("has [SqlParam(…)] without IsTableType");
    }

    [Fact]
    public void A_DateTime_read_at_two_precisions_is_OMSQL027()
    {
        Messages(Run("""
            [Sql("INSERT INTO dbo.Stamp (Id, At, At2) SELECT j.Id, j.At, k.At FROM OPENJSON(@rows) WITH (Id int '$.Id', At datetime '$.At', At2 datetime2(7) '$.At2') AS j JOIN OPENJSON(@rows) WITH (Id int '$.Id', At datetime2(7) '$.At') AS k ON k.Id = j.Id;")]
            public static partial Task<int> M(ISqlSession s, IReadOnlyList<Stamped> rows, CancellationToken ct);
            """)).Should().Contain(m => m.Contains("read as datetime or smalldatetime (to the millisecond) and as another date type", StringComparison.Ordinal));
    }

    [Fact]
    public void SqlIgnore_on_a_records_parameter_and_a_nullable_list_compile_clean()
    {
        var run = GeneratorHarness.Run(
            GeneratorHarness.Metadata + "\n" + StampTable,
            GeneratorHarness.Usings + Rows + "\npublic sealed record Noted(string Sku, [SqlIgnore] string Note);\npublic static partial class Q\n{\n" + """
                [Sql("SELECT i.ItemId FROM dbo.Item AS i JOIN OPENJSON(@rows) WITH (Sku varchar(8000) '$.Sku') AS j ON j.Sku = i.Sku;")]
                public static partial Task<IReadOnlyList<int>> M(ISqlSession s, IReadOnlyList<Noted>? rows, CancellationToken ct);
                [Sql("SELECT ItemId FROM dbo.Item WHERE ItemId IN (SELECT value FROM OPENJSON(@ids) WITH (value int '$'));")]
                public static partial Task<IReadOnlyList<int>> N(ISqlSession s, IReadOnlyList<int>? ids, CancellationToken ct);
            """ + "\n}\n");
        Clean(run);
        run.GeneratedSources.Should().Contain(g => g.Contains("SqlJson.Array(rows!, ", StringComparison.Ordinal)).And.Contain(g => g.Contains("SqlJson.Array(ids!, ", StringComparison.Ordinal));
    }
}
