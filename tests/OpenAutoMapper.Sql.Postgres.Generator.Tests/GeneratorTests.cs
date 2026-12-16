using System.Linq;
using FluentAssertions;
using Xunit;
using static OpenAutoMapper.Sql.Postgres.Generator.Tests.GeneratorHarness;

namespace OpenAutoMapper.Sql.Postgres.Generator.Tests;

public sealed class GeneratorTests
{
    private const string Row = """
        public sealed record Item(long ItemId, string Sku, string? Name, decimal Price);
        """;

    private const string FindSql = "select item_id as ItemId, sku, name, price from shop.item where sku = @sku";

    private static string Queries(string body) => Usings + "\nnamespace Shop;\n" + Row + "\npublic static partial class Q\n{\n" + body + "\n}\n";

    private const string Find = $$"""
            [Sql("{{FindSql}}")]
            public static partial Task<Item?> FindAsync(this ISqlSession session, string sku, CancellationToken cancellationToken);
        """;

    [Fact]
    public void An_undescribed_query_builds_with_a_warning_and_maps_by_name()
    {
        var run = Run(Queries(Find));

        run.CompilationErrors.Should().BeEmpty();
        run.Ids().Should().Equal("OMSQL021");
        var code = run.GeneratedSources.Single();
        code.Should().Contain("new global::Npgsql.NpgsqlParameter<string> { NpgsqlDbType = global::NpgsqlTypes.NpgsqlDbType.Text, TypedValue = sku }");
        code.Should().Contain("CreateCommand(@\"select item_id as ItemId, sku, name, price from shop.item where sku = $1\")", "a single statement is sent with positional placeholders");
        code.Should().Contain("[assembly: global::OpenAutoMapper.Sql.SqlQueryAttribute(@\"Shop.Q.FindAsync\", @\"" + FindSql + "\"", "the registry keeps the SQL as written, for the describer");
        code.Should().Contain("(__reader, __o) =>", "an undescribed result is resolved by name once");
        code.Should().Contain("SqlShape.NullColumn<string>", "a non-nullable member of an unknown column is checked");
        code.Should().Contain("Provider = \"postgres\"");
    }

    [Fact]
    public void A_described_query_is_checked_and_read_by_position()
    {
        var description = Describe("Shop.Q.FindAsync", FindSql, [("sku", "text")],
            ("itemid", "bigint", "not null"), ("sku", "character varying", "not null"), ("name", "text", "null"), ("price", "numeric", "not null"));

        var run = Run(Queries(Find), Usings + "\n" + description);

        run.CompilationErrors.Should().BeEmpty();
        run.GeneratorDiagnostics.Should().BeEmpty();
        var code = run.GeneratedSources.Single();
        code.Should().Contain("static __reader => new global::Shop.Item(__reader.GetInt64(0), __reader.GetString(1), __reader.IsDBNull(2) ? null : __reader.GetString(2), __reader.GetDecimal(3))");
        code.Should().NotContain("NullColumn", "every non-nullable member reads a NOT NULL column");
    }

    [Fact]
    public void A_stale_description_is_ignored_with_a_warning()
    {
        var description = Describe("Shop.Q.FindAsync", FindSql + " ", [("sku", "text")], ("itemid", "bigint", "not null"));

        var run = Run(Queries(Find), Usings + "\n" + description);

        run.CompilationErrors.Should().BeEmpty();
        run.GeneratorDiagnostics.Should().ContainSingle(d => d.Id == "OMSQL021" && d.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Contains("changed since it was described"));
    }

    [Fact]
    public void Described_columns_must_fit_the_members()
    {
        var description = Describe("Shop.Q.FindAsync", FindSql, [("sku", "text")],
            ("itemid", "bigint", "not null"), ("sku", "integer", "not null"), ("name", "text", "null"), ("price", "numeric", "null"), ("extra", "text", ""));

        var run = Run(Queries(Find), Usings + "\n" + description);

        run.Ids().Should().BeEquivalentTo(["OMSQL012", "OMSQL012", "OMSQL010"], "sku is an integer, a nullable price meets a decimal, nothing reads extra");
        run.GeneratedSources.Single().Should().Contain("throw new global::System.InvalidOperationException", "a method with build errors gets a throwing body");
    }

    [Fact]
    public void An_unknown_nullability_is_checked_when_read()
    {
        const string sql = "select count(*) as total, max(sku) as sku from shop.item";
        var description = Describe("Shop.Q.StatsAsync", sql, [], ("total", "bigint", ""), ("sku", "character varying", ""));
        var body = $$"""
                public sealed record Stats(long Total, string? Sku);
                [Sql("{{sql}}")]
                public static partial Task<Stats?> StatsAsync(this ISqlSession session, CancellationToken cancellationToken);
            """;

        var run = Run(Queries(body), Usings + "\n" + description);

        run.CompilationErrors.Should().BeEmpty();
        run.GeneratorDiagnostics.Should().BeEmpty();
        run.GeneratedSources.Single().Should().Contain("__reader.IsDBNull(0) ? global::OpenAutoMapper.Sql.SqlShape.NullColumn<long>(@\"Shop.Q.StatsAsync\", @\"Total\") : __reader.GetInt64(0)");
    }

    [Fact]
    public void Parameters_are_checked_against_the_sql()
    {
        var body = """
                [Sql("select item_id from shop.item where sku = @sku and name = @nmae")]
                public static partial Task<long?> IdAsync(this ISqlSession session, string sku, string name, CancellationToken cancellationToken);
            """;

        var run = Run(Queries(body));

        run.Ids().Should().BeEquivalentTo(["OMSQL003", "OMSQL004"], "@nmae is no parameter (PostgreSQL would read '@' as an operator), name is unused");
    }

    // Found by the final security review: placeholders match parameters ignoring case, so of id and ID one value went
    // to both (no diagnostic).
    [Fact]
    public void Parameters_that_differ_only_by_case_are_an_error()
    {
        var body = """
                [Sql("select item_id from shop.item where item_id = @id")]
                public static partial Task<long?> IdAsync(this ISqlSession session, long id, long ID, CancellationToken cancellationToken);
            """;

        var run = Run(Queries(body));

        run.GeneratorDiagnostics.Should().Contain(d => d.Id == "OMSQL002" && d.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Contains("differ only by case"));
        run.GeneratedSources.Single(c => c.Contains("IdAsync")).Should().NotContain("__command.Parameters.Add", "an error gets a throwing body");
    }

    [Fact]
    public void A_colon_placeholder_uses_the_parameter()
    {
        var body = """
                [Sql("select item_id from shop.item where sku = :sku")]
                public static partial Task<long?> IdAsync(this ISqlSession session, string sku, CancellationToken cancellationToken);
            """;

        Run(Queries(body)).Ids().Should().Equal("OMSQL021");
    }

    [Fact]
    public void Parameter_types_follow_the_CSharp_types()
    {
        var body = """
                public enum Grade : byte { A, B }
                [Sql("update shop.item set grade = @grade, seen = @seen, at = @at, day = @day, attrs = @attrs, tags = @tags, version = @version where item_id = any(@ids) and owner = @owner")]
                public static partial Task<int> UpdateAsync(this ISqlSession session, Grade grade, DateTimeOffset? seen, DateTime at, DateOnly day,
                    [SqlParam("jsonb")] string attrs, List<string> tags, uint version, IReadOnlyList<long> ids, Guid? owner, CancellationToken cancellationToken);
            """;

        var run = Run(Queries(body));

        run.CompilationErrors.Should().BeEmpty();
        var code = run.GeneratedSources.Single();
        code.Should().Contain("new global::Npgsql.NpgsqlParameter<short> { NpgsqlDbType = global::NpgsqlTypes.NpgsqlDbType.Smallint, TypedValue = (short)grade }");
        code.Should().Contain("new global::Npgsql.NpgsqlParameter<global::System.DateTimeOffset?> { NpgsqlDbType = global::NpgsqlTypes.NpgsqlDbType.TimestampTz, TypedValue = seen?.ToUniversalTime() }");
        code.Should().Contain("new global::Npgsql.NpgsqlParameter<global::System.DateTime> { TypedValue = at }", "Npgsql types a DateTime by its Kind");
        code.Should().Contain("{ DataTypeName = @\"jsonb\", TypedValue = attrs }");
        code.Should().Contain("new global::Npgsql.NpgsqlParameter<global::System.Collections.Generic.List<string>> { NpgsqlDbType = global::NpgsqlTypes.NpgsqlDbType.Array | global::NpgsqlTypes.NpgsqlDbType.Text, TypedValue = tags }");
        code.Should().Contain("NpgsqlDbType = global::NpgsqlTypes.NpgsqlDbType.Xid, TypedValue = version");
        code.Should().Contain("new global::Npgsql.NpgsqlParameter<global::System.Collections.Generic.IList<long>> { NpgsqlDbType = global::NpgsqlTypes.NpgsqlDbType.Array | global::NpgsqlTypes.NpgsqlDbType.Bigint, TypedValue = ids as global::System.Collections.Generic.IList<long> ?? global::System.Linq.Enumerable.ToArray(ids) }", "an IReadOnlyList is passed as the IList it usually is");
        code.Should().Contain("set grade = $1, seen = $2, at = $3, day = $4, attrs = $5, tags = $6, version = $7 where item_id = any($8) and owner = $9");
        code.Should().Contain("ExecuteNonQueryAsync", "Task<int> on SQL that returns no rows is the row count");
    }

    [Fact]
    public void A_count_is_a_scalar_and_an_update_with_returning_returns_a_value()
    {
        var body = """
                [Sql("select count(*)::int from shop.item")]
                public static partial Task<int> CountAsync(this ISqlSession session, CancellationToken cancellationToken);

                [Sql("update shop.item set price = @price where item_id = @id and xmin = @version returning xmin")]
                public static partial Task<uint?> SetPriceAsync(this ISqlSession session, decimal price, long id, uint version, CancellationToken cancellationToken);
            """;

        var run = Run(Queries(body));

        run.CompilationErrors.Should().BeEmpty();
        run.GeneratedSources.Should().Contain(c => c.Contains("CountAsync") && c.Contains("QueryFirstOrDefaultAsync<int>"));
        run.GeneratedSources.Should().Contain(c => c.Contains("SetPriceAsync") && c.Contains("QueryFirstOrDefaultAsync<uint?>"));
    }

    [Fact]
    public void ISqlSession_with_both_generators_is_ambiguous()
    {
        var run = Run([Queries(Find)], withSqlServer: true, includeSqlServerGenerator: true);

        run.Ids().Should().Equal("OMSQL022");
        run.CompilationErrors.Should().BeEmpty("the PostgreSQL generator writes a throwing body; the SQL Server generator stays out");
        run.GeneratedSources.Should().ContainSingle().Which.Should().Contain("throw new global::System.InvalidOperationException");
    }

    [Fact]
    public void A_provider_s_runtime_without_its_generator_takes_nothing_away()
    {
        // A project that gets the SQL Server runtime transitively (not its generator) keeps its methods PostgreSQL's,
        // and the reverse: only the generators that run decide.
        Run([Queries(Find)], withSqlServer: true).Ids().Should().Equal("OMSQL021");
        var sqlServerOnly = Run([Queries(Find)], withSqlServer: true, includeSqlServerGenerator: true, includePostgresGenerator: false);
        sqlServerOnly.GeneratedSources.Should().ContainSingle().Which.Should().Contain("OpenAutoMapper.Sql.SqlServer.Generator");
    }

    [Fact]
    public void Each_provider_writes_its_own_session_type_s_methods()
    {
        var body = """
                [Sql("select item_id as ItemId, sku, name, price from shop.item where sku = @sku")]
                public static partial Task<Item?> PgAsync(this PostgresSession session, string sku, CancellationToken cancellationToken);
            """;

        var run = Run([Queries(body)], withSqlServer: true, includeSqlServerGenerator: true);

        run.CompilationErrors.Should().BeEmpty();
        run.Ids().Should().Equal("OMSQL021");
        run.GeneratedSources.Should().ContainSingle().Which.Should().Contain("OpenAutoMapper.Sql.Postgres.Generator");
    }

    [Fact]
    public void More_than_one_row_returning_statement_is_an_error()
    {
        var body = """
                [Sql("select 1 as a; select 2 as a")]
                public static partial Task<int> TwoAsync(this ISqlSession session, CancellationToken cancellationToken);
            """;

        Run(Queries(body)).Ids().Should().Contain("OMSQL014");
    }

    [Fact]
    public void A_repeated_placeholder_is_one_parameter_and_several_statements_keep_names()
    {
        var body = """
                [Sql("select item_id from shop.item where sku = @sku or name = @SKU or note = :sku")]
                public static partial Task<long?> OneAsync(this ISqlSession session, string sku, CancellationToken cancellationToken);

                [Sql("update shop.item set price = @price where sku = @sku; select count(*) from shop.item where sku = @sku")]
                public static partial Task<long> TwoAsync(this ISqlSession session, decimal price, string sku, CancellationToken cancellationToken);
            """;

        var run = Run(Queries(body));

        run.CompilationErrors.Should().BeEmpty();
        var one = run.GeneratedSources.Single(c => c.Contains("OneAsync"));
        one.Should().Contain("where sku = $1 or name = $1 or note = $1").And.Contain("TypedValue = sku }");
        one.Split("Parameters.Add(").Length.Should().Be(2, "one parameter for the three placeholders");
        var two = run.GeneratedSources.Single(c => c.Contains("TwoAsync"));
        two.Should().Contain("{ ParameterName = @\"price\", NpgsqlDbType").And.Contain("{ ParameterName = @\"sku\", NpgsqlDbType").And.Contain("where sku = @sku;");
    }

    // Each of these hides a placeholder from one of Npgsql and PostgreSQL (found in review): an unbound '@id' would run as
    // PostgreSQL's absolute-value operator. The scan reads as Npgsql does, and refuses where the two read differently.
    [Theory]
    [InlineData("select 1 from t where tenant = @tenant -- note\rand id = @id", "@id")]
    [InlineData("select 1 from t where x = E'a'\n'\\'' and id = @id and tenant = @tenant", "@id")]
    public void A_placeholder_hidden_from_the_scan_is_still_found(string sql, string expected)
    {
        var body = $$"""
                [Sql("{{sql.Replace("\\", "\\\\").Replace("\r", "\\r").Replace("\n", "\\n")}}")]
                public static partial Task<int> GoAsync(this ISqlSession session, string tenant, CancellationToken cancellationToken);
            """;

        var run = Run(Queries(body));

        run.GeneratorDiagnostics.Should().Contain(d => d.Id == "OMSQL003" && d.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Contains(expected));
    }

    [Theory]
    [InlineData("select сумма$$ from t where id = @tenant and x = '$$'")]
    [InlineData("select my_e'\\', @tenant")]
    [InlineData("select $ф$ @tenant $ф$")]
    public void SQL_Npgsql_and_PostgreSQL_read_differently_is_an_error(string sql)
    {
        var body = $$"""
                [Sql("{{sql.Replace("\\", "\\\\")}}")]
                public static partial Task<int> GoAsync(this ISqlSession session, string tenant, CancellationToken cancellationToken);
            """;

        Run(Queries(body)).GeneratorDiagnostics.Should().Contain(d => d.Id == "OMSQL001" && d.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Contains("read it differently"));
    }

    // Found porting a real store: a list of non-nullable strings wrote `IsDBNull ? default : ...`, a null into string
    // (CS8603, an error under TreatWarningsAsErrors). A list's element is read as a member is.
    [Fact]
    public void A_list_of_scalars_reads_each_element_as_a_member()
    {
        const string sql = "select data::text from shop.item where sku = @sku";
        var body = $$"""
                [Sql("{{sql}}")]
                public static partial Task<IReadOnlyList<string>> DataAsync(this ISqlSession session, string sku, CancellationToken cancellationToken);

                [Sql("select sku from shop.item")]
                public static partial Task<IReadOnlyList<string>> SkusAsync(this ISqlSession session, CancellationToken cancellationToken);

                [Sql("select name from shop.item")]
                public static partial Task<IReadOnlyList<string?>> NamesAsync(this ISqlSession session, CancellationToken cancellationToken);
            """;
        var description = Describe("Shop.Q.SkusAsync", "select sku from shop.item", [], ("sku", "character varying", "not null"));

        var run = Run(Queries(body), Usings + "\n" + description);

        run.CompilationErrors.Should().BeEmpty();
        run.Output.GetDiagnostics().Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Warning && d.Location.SourceTree?.FilePath.EndsWith(".g.cs", System.StringComparison.Ordinal) == true)
            .Should().BeEmpty("generated code is warning-free under nullable");
        run.GeneratedSources.Single(c => c.Contains("DataAsync")).Should().Contain("SqlShape.NullColumn<string>", "an unknown column into a non-nullable element is checked");
        run.GeneratedSources.Single(c => c.Contains("SkusAsync")).Should().Contain("static __reader => __reader.GetString(0)", "a NOT NULL column is read as it is");
        run.GeneratedSources.Single(c => c.Contains("NamesAsync")).Should().Contain("__reader.IsDBNull(0) ? null : __reader.GetString(0)");
    }

    [Fact]
    public void Positional_placeholders_are_rejected_to_prevent_aliasing_with_rewritten_parameters()
    {
        var body = """
                [Sql("select item_id from shop.item where sku = @sku and item_id = $1")]
                public static partial Task<long?> FindAsync(this ISqlSession session, string sku, CancellationToken cancellationToken);
            """;

        var run = Run(Queries(body));

        run.GeneratorDiagnostics.Should().Contain(d => d.Id == "OMSQL001" && d.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Contains("positional placeholders"));
        run.GeneratedSources.Single().Should().Contain("throw new global::System.InvalidOperationException");
    }

    [Fact]
    public void A_list_of_bytes_is_rejected_as_an_unsupported_array_parameter()
    {
        var body = """
                [Sql("select count(*)::int from shop.item where grade = any(@grades)")]
                public static partial Task<int> CountAsync(this ISqlSession session, List<byte> grades, CancellationToken cancellationToken);
            """;

        var run = Run(Queries(body));

        run.Ids().Should().Contain("OMSQL015");
    }

    [Fact]
    public void Overloaded_methods_match_their_own_descriptions_by_key()
    {
        const string byId = "select sku from shop.item where item_id = @id";
        const string bySku = "select sku from shop.item where sku = @sku";
        var body = $$"""
                [Sql("{{byId}}")]
                public static partial Task<string?> FindAsync(this ISqlSession session, long id, CancellationToken cancellationToken);

                [Sql("{{bySku}}")]
                public static partial Task<string?> FindAsync(this ISqlSession session, string sku, CancellationToken cancellationToken);
            """;
        var descriptions = Usings + "\n"
            + Describe("Shop.Q.FindAsync", byId, [("id", "bigint")], ("sku", "character varying", "not null")) + "\n"
            + Describe("Shop.Q.FindAsync", bySku, [("sku", "text")], ("sku", "character varying", "not null"));

        var run = Run(Queries(body), descriptions);

        run.CompilationErrors.Should().BeEmpty();
        run.GeneratorDiagnostics.Should().BeEmpty("each overload resolves its own description by (Name, Key)");
    }

    [Fact]
    public void Enum_columns_use_non_generic_integer_getters()
    {
        const string sql = "select grade from shop.item where item_id = @id";
        var body = $$"""
                public enum Grade : short { Low = 1, High = 2 }
                public sealed record Rated(Grade Grade);
                [Sql("{{sql}}")]
                public static partial Task<Rated?> RateAsync(this ISqlSession session, long id, CancellationToken cancellationToken);
            """;
        var description = Usings + "\n" + Describe("Shop.Q.RateAsync", sql, [("id", "bigint")], ("grade", "smallint", "not null"));

        var run = Run(Queries(body), description);

        run.CompilationErrors.Should().BeEmpty();
        run.GeneratorDiagnostics.Should().BeEmpty();
        run.GeneratedSources.Single().Should().Contain("checked((global::Shop.Q.Grade)__reader.GetInt16(0))");
    }

    // Integration of the OData sample (1.3.0): a byte member (SQL Server's tinyint, OData's Edm.Byte) over PostgreSQL's
    // smallint, its only one-byte-capable column, builds once described and reads with a checked narrowing, as an enum does.
    [Fact]
    public void A_byte_member_reads_a_smallint_column_checked()
    {
        const string sql = "select grade from shop.item where item_id = @id";
        var body = $$"""
                public sealed record Graded(byte Grade);
                [Sql("{{sql}}")]
                public static partial Task<Graded?> GradeAsync(this ISqlSession session, long id, CancellationToken cancellationToken);
            """;
        var description = Usings + "\n" + Describe("Shop.Q.GradeAsync", sql, [("id", "bigint")], ("grade", "smallint", "not null"));

        var run = Run(Queries(body), description);

        run.CompilationErrors.Should().BeEmpty();
        run.GeneratorDiagnostics.Should().BeEmpty();
        run.GeneratedSources.Single().Should().Contain("checked((byte)__reader.GetInt16(0))");
    }

    // Shipped in 1.2.0 and found by Windows CI: a Windows checkout gives a multi-line SQL literal CRLF line endings, so
    // the key no longer matched a description prepared on macOS or Linux (OMSQL021, an error under warnings-as-errors).
    [Fact]
    public void Line_endings_do_not_change_the_description_key()
    {
        PostgresEmitter.DescriptionKey("select sku\r\nfrom shop.item\r\nwhere sku = @sku", ["sku:text"])
            .Should().Be(PostgresEmitter.DescriptionKey("select sku\nfrom shop.item\nwhere sku = @sku", ["sku:text"]))
            .And.Be(PostgresEmitter.DescriptionKey("select sku\rfrom shop.item\rwhere sku = @sku", ["sku:text"]));
        PostgresEmitter.DescriptionKey("select sku\nfrom shop.item", []).Should().NotBe(PostgresEmitter.DescriptionKey("select sku from shop.item", []), "other whitespace still counts");
    }

    [Fact]
    public void A_description_prepared_with_LF_applies_to_the_same_SQL_checked_out_with_CRLF()
    {
        const string lf = "select sku\nfrom shop.item\nwhere sku = @sku";
        var body = """
                [Sql("select sku\r\nfrom shop.item\r\nwhere sku = @sku")]
                public static partial Task<string?> SkuAsync(this ISqlSession session, string sku, CancellationToken cancellationToken);
            """;
        var description = Describe("Shop.Q.SkuAsync", lf, [("sku", "text")], ("sku", "character varying", "not null"));

        var run = Run(Queries(body), Usings + "\n" + description);

        run.Ids().Should().NotContain("OMSQL021");
        run.CompilationErrors.Should().BeEmpty();
    }

    [Fact]
    public void ValueTask_methods_generate_typed_PostgresExecution_calls()
    {
        const string findSql = "select item_id, sku from shop.item where sku = @sku";
        const string listSql = "select item_id, sku from shop.item order by item_id";
        const string countSql = "select count(*) from shop.item";
        const string updateSql = "update shop.item set sku = @sku where item_id = @id";
        const string execSql = "delete from shop.item where item_id = @id";
        var body = $$"""
                public sealed record Mini(long ItemId, string Sku);
                [Sql("{{findSql}}")]
                public static partial ValueTask<Mini?> FindAsync(this ISqlSession session, string sku, CancellationToken cancellationToken);
                [Sql("{{listSql}}")]
                public static partial ValueTask<IReadOnlyList<Mini>> ListAsync(this ISqlSession session, CancellationToken cancellationToken);
                [Sql("{{countSql}}")]
                public static partial ValueTask<long> CountAsync(this ISqlSession session, CancellationToken cancellationToken);
                [Sql("{{updateSql}}")]
                public static partial ValueTask<int> RenameAsync(this ISqlSession session, string sku, long id, CancellationToken cancellationToken);
                [Sql("{{execSql}}")]
                public static partial ValueTask DeleteAsync(this ISqlSession session, long id, CancellationToken cancellationToken);
            """;
        var descriptions = Usings + "\n"
            + Describe("Shop.Q.FindAsync", findSql, [("sku", "text")], ("item_id", "bigint", "not null"), ("sku", "text", "not null")) + "\n"
            + Describe("Shop.Q.ListAsync", listSql, [], ("item_id", "bigint", "not null"), ("sku", "text", "not null")) + "\n"
            + Describe("Shop.Q.CountAsync", countSql, [], ("count", "bigint", "")) + "\n"
            + Describe("Shop.Q.RenameAsync", updateSql, [("sku", "text"), ("id", "bigint")]) + "\n"
            + Describe("Shop.Q.DeleteAsync", execSql, [("id", "bigint")]);

        var run = Run(Queries(body), descriptions);

        run.CompilationErrors.Should().BeEmpty();
        run.GeneratorDiagnostics.Should().BeEmpty();
        run.GeneratedSources.Should().Contain(s => s.Contains("PostgresExecution.QueryFirstOrDefaultValueTaskAsync<global::Shop.Q.Mini>(__command, session.VerifyShape ?"));
        run.GeneratedSources.Should().Contain(s => s.Contains("PostgresExecution.QueryListValueTaskAsync<global::Shop.Q.Mini>(__command, session.VerifyShape ?"));
        run.GeneratedSources.Should().Contain(s => s.Contains("PostgresExecution.QueryFirstOrDefaultValueTaskAsync<long>(__command,"));
        run.GeneratedSources.Should().Contain(s => s.Contains("PostgresExecution.ExecuteNonQueryValueTaskAsync(__command,"));
        run.GeneratedSources.Should().Contain(s => s.Contains("PostgresExecution.ExecuteValueTaskAsync(__command,"));
    }

    [Fact]
    public void SqlColumnName_and_Column_attributes_map_columns_to_differently_named_members()
    {
        const string sql = "select subscription_id, expires_at from shop.sub where subscription_id = @id";
        var body = $$"""
                public sealed record SubRow(
                    [SqlColumnName("subscription_id")] long Id,
                    [property: System.ComponentModel.DataAnnotations.Schema.Column("expires_at")] DateTimeOffset ExpirationDateTime);
                [Sql("{{sql}}")]
                public static partial ValueTask<SubRow?> FindSubAsync(this ISqlSession session, long id, CancellationToken cancellationToken);
            """;
        var description = Usings + "\n" + Describe(
            "Shop.Q.FindSubAsync",
            sql,
            [("id", "bigint")],
            ("subscription_id", "bigint", "not null"),
            ("expires_at", "timestamp with time zone", "not null"));

        var run = Run(Queries(body), description);

        run.CompilationErrors.Should().BeEmpty();
        run.GeneratorDiagnostics.Should().BeEmpty();
        run.GeneratedSources.Single().Should().Contain("new global::Shop.Q.SubRow(__reader.GetInt64(0), __reader.GetFieldValue<global::System.DateTimeOffset>(1))");
    }

    [Fact]
    public void PostgresSession_From_validates_DbConnection_and_preserves_VerifyShape()
    {
        using var conn = new Npgsql.NpgsqlConnection();
        System.Data.Common.DbConnection dbConn = conn;
        var session = dbConn.AsPostgresSession();
        session.Connection.Should().BeSameAs(conn);
        session.VerifyShape.Should().BeTrue();
        var fast = new OpenAutoMapper.Sql.Postgres.PostgresSession(conn) { VerifyShape = false };
        fast.VerifyShape.Should().BeFalse();
        ((OpenAutoMapper.Sql.ISqlSession)fast).VerifyShape.Should().BeFalse();
    }
}
