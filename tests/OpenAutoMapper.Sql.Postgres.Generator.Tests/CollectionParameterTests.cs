using System;
using System.Globalization;
using System.Linq;
using FluentAssertions;
using Xunit;
using static OpenAutoMapper.Sql.Postgres.Generator.Tests.GeneratorHarness;

namespace OpenAutoMapper.Sql.Postgres.Generator.Tests;

/// <summary>
/// Lists (1.4.0 S5) on PostgreSQL: values are arrays, as before; rows are sent as jsonb for jsonb_to_recordset, with the
/// keys the SQL's column definition list names.
/// </summary>
public sealed class CollectionParameterTests
{
    private const string Rows = """
        public sealed record NewNote(long ItemId, string Body);
        public sealed class Stamped { public long Id { get; set; } public DateTime At { get; set; } public DateTime Local { get; set; } }
        """;

    private static GeneratorRun RunQueries(string body) => Run(Usings + "\nnamespace Shop;\n" + Rows + "\npublic static partial class Q\n{\n" + body + "\n}\n");

    private static string[] Errors(GeneratorRun run) =>
        run.GeneratorDiagnostics.Where(d => d.Id != "OMSQL021").Select(d => d.Id + " " + d.GetMessage(CultureInfo.InvariantCulture)).ToArray();

    [Fact]
    public void A_list_of_rows_is_jsonb_with_the_keys_the_column_list_names()
    {
        var run = RunQueries("""
                [Sql("insert into shop.note (item_id, body) select r.item_id, r.body from jsonb_to_recordset(@rows) as r(item_id bigint, \"Body\" text)")]
                public static partial Task<int> AddAsync(this ISqlSession session, IReadOnlyList<NewNote> rows, CancellationToken cancellationToken);
            """);
        Errors(run).Should().BeEmpty();
        run.CompilationErrors.Should().BeEmpty();
        var code = run.GeneratedSources.Single();
        code.Should().Contain("new global::Npgsql.NpgsqlParameter<string> { NpgsqlDbType = global::NpgsqlTypes.NpgsqlDbType.Jsonb, TypedValue = global::OpenAutoMapper.Sql.SqlJson.Array(rows, static (__w, __r) =>")
            .And.Contain("__w.WriteNumber(\"item_id\"u8, __r.ItemId);", "jsonb_to_recordset matches keys exactly: item_id, not ItemId")
            .And.Contain("__w.WriteString(\"Body\"u8, __r.Body);", "a quoted column keeps its case")
            .And.Contain("jsonb_to_recordset($1)");
    }

    [Fact]
    public void A_DateTime_read_as_timestamptz_is_written_as_UTC()
    {
        var run = RunQueries("""
                [Sql("select r.id from jsonb_to_recordset(@rows) r(id bigint, at timestamp with time zone, local timestamp)")]
                public static partial Task<IReadOnlyList<long>> IdsAsync(this ISqlSession session, IReadOnlyList<Stamped> rows, CancellationToken cancellationToken);
            """);
        Errors(run).Should().BeEmpty();
        run.GeneratedSources.Single().Should().Contain("WriteDateTimeUtc(__w, __r.At);").And.Contain("WriteDateTime(__w, __r.Local, false);");
    }

    [Theory]
    [InlineData("select count(*) from jsonb_array_elements(@rows)", "is sent as jsonb, so the SQL must read it with jsonb_to_recordset(@rows) AS r(<column> <type>, …) and use it nowhere else (json_to_recordset reads json)")]
    [InlineData("select count(*) from jsonb_to_recordset(@rows) as r(item_id bigint, body text) where @rows is not null", "is sent as jsonb, so the SQL must read it with jsonb_to_recordset(@rows) AS r(<column> <type>, …) and use it nowhere else (json_to_recordset reads json)")]
    [InlineData("select count(*) from jsonb_to_recordset(@rows) as r(item_id bigint, body text, extra int)", "is a list of Shop.NewNote, which has no member for column 'extra' of jsonb_to_recordset")]
    [InlineData("select count(*) from jsonb_to_recordset(@rows) as r(item_id bigint)", "has member 'Shop.NewNote.Body' that no jsonb_to_recordset column reads; read it or mark it [SqlIgnore]")]
    public void Any_other_use_is_OMSQL027(string sql, string reason)
    {
        var run = RunQueries($$"""
                [Sql("{{sql}}")]
                public static partial Task<long> CountAsync(this ISqlSession session, IReadOnlyList<NewNote> rows, CancellationToken cancellationToken);
            """);
        Errors(run).Should().Contain("OMSQL027 List parameter 'rows' of 'Shop.Q.CountAsync' " + reason);
    }

    [Fact]
    public void A_SqlParam_on_a_row_list_is_OMSQL027()
    {
        var run = RunQueries("""
                [Sql("select count(*) from jsonb_to_recordset(@rows) as r(item_id bigint, body text)")]
                public static partial Task<long> CountAsync(this ISqlSession session, [SqlParam("jsonb")] IReadOnlyList<NewNote> rows, CancellationToken cancellationToken);
            """);
        Errors(run).Should().Contain("OMSQL027 List parameter 'rows' of 'Shop.Q.CountAsync' has [SqlParam(…)], which doesn't apply to a list of rows sent as jsonb; remove it");
    }

    [Fact]
    public void A_DateTime_read_as_timestamptz_and_as_timestamp_is_OMSQL027()
    {
        var run = RunQueries("""
                [Sql("select r.id from jsonb_to_recordset(@rows) r(id bigint, at timestamptz, local timestamp) union all select r2.id from jsonb_to_recordset(@rows) r2(id bigint, at timestamp, local timestamp)")]
                public static partial Task<IReadOnlyList<long>> IdsAsync(this ISqlSession session, IReadOnlyList<Stamped> rows, CancellationToken cancellationToken);
            """);
        Errors(run).Should().Contain("OMSQL027 List parameter 'rows' of 'Shop.Q.IdsAsync' has member 'Shop.Stamped.At' read as timestamptz and as timestamp; jsonb holds one value for it, an instant or a wall-clock time");
    }

    [Fact]
    public void A_list_of_values_stays_an_array()
    {
        var run = RunQueries("""
                [Sql("select item_id from shop.item where sku = any(@skus)")]
                public static partial Task<IReadOnlyList<long>> IdsAsync(this ISqlSession session, IReadOnlyList<string> skus, CancellationToken cancellationToken);
            """);
        Errors(run).Should().BeEmpty();
        run.GeneratedSources.Single().Should().Contain("NpgsqlDbType = global::NpgsqlTypes.NpgsqlDbType.Array | global::NpgsqlTypes.NpgsqlDbType.Text");
    }

    [Theory]
    [InlineData("jsonb_to_recordset(@p) r(a int)", "a:int")]
    [InlineData("JSONB_TO_RECORDSET ( @p ) AS \"R x\" ( A int , \"B c\" numeric(12, 2), t timestamp with time zone )", "a:int|B c:numeric(12, 2)|t:timestamp with time zone")]
    [InlineData("json_to_recordset(@p) as r(a text)", null)]
    [InlineData("jsonb_to_recordset(@p::jsonb) as (a int)", "a:int")]
    [InlineData("jsonb_to_recordset( /* list */ @p ) -- rows\n r(a int /* key */, \"Item\"\"Id\" bigint)", "a:int|Item\"Id:bigint")]
    [InlineData("jsonb_to_recordset(@p) r(ÄB int)", "Äb:int")]
    [InlineData("jsonb_to_recordset( -- the list\n @p) as r(a int)", "a:int")]
    [InlineData("select $$--$$ as x, r.a from jsonb_to_recordset(@p) r(a int)", "a:int")]
    [InlineData("select $t$ -- $t$, r.a from jsonb_to_recordset(@p) r(a int)", "a:int")]
    [InlineData("select /* -- */ r.a from jsonb_to_recordset(/* y -- z */@p) r(a int)", "a:int")]
    [InlineData("select E'it\\'s -- x', r.a from jsonb_to_recordset(@p) r(a int)", "a:int")]
    [InlineData("select 'a\n-- b', r.a from jsonb_to_recordset(@p) r(a int)", "a:int")]
    [InlineData("select /* a\n -- b */ r.a from jsonb_to_recordset(\n@p) r(a int)", "a:int")]
    [InlineData("jsonb_to_recordset(@p /* x /* y */ z */) r(a /* k /* n */ */ int)", "a:int")]
    [InlineData("select a$$b$, r.a from jsonb_to_recordset(@p) r(a int)", "a:int")]
    [InlineData("jsonb_to_recordset(@p) r(a int /* \"x */, b text)", "a:int|b:text")]
    [InlineData("jsonb_array_elements(@p)", null)]
    [InlineData("jsonb_to_recordset(@p)", null)]
    [InlineData("jsonb_to_recordset(@p || '[]') r(a int)", null)]
    public void The_column_definition_list_is_read_around_the_placeholder(string sql, string? expected)
    {
        var start = sql.IndexOf("@p", StringComparison.Ordinal);
        var columns = OpenAutoMapper.Sql.Postgres.Generator.PostgresEmitter.RecordsetColumns(sql, start, 2);
        (columns is null ? null : string.Join("|", columns.Select(c => c.Name + ":" + c.Type))).Should().Be(expected);
    }
}
