using System.Linq;
using FluentAssertions;
using Xunit;

namespace OpenAutoMapper.Sql.Postgres.Generator.Tests;

/// <summary>The scan must read placeholders exactly as Npgsql does (ADR 0003 D4), or a parameter is checked that Npgsql won't send.</summary>
public sealed class PgSqlTextTests
{
    private static string[] Names(string sql) => PgSqlText.Scan(sql).Statements.SelectMany(s => s.Placeholders).Select(p => p.Prefix + p.Name).ToArray();

    [Theory]
    [InlineData("select * from t where a = @a and b = :b", new[] { "@a", ":b" })]
    [InlineData("select a::text, b::int from t where c = @c", new[] { "@c" })]
    [InlineData("select 1 where doc @@ to_tsquery(@q) and x @> @y", new[] { "@q", "@y" })]
    [InlineData("select 1 where doc @@to_tsquery(@q)", new[] { "@q" })]
    [InlineData("select make_interval(secs => @p1)", new[] { "@p1" })]
    [InlineData("select '@a', E'it\\'s @b', $$ @c $$, $tag$ @d $tag$, \"@e\" from t where x = @f", new[] { "@f" })]
    [InlineData("select 1 -- @a\n/* @b /* nested @c */ @d */ where x = @e", new[] { "@e" })]
    [InlineData("select @a.b, @_x1", new[] { "@a.b", "@_x1" })]
    [InlineData("select $1, arr[1:2] from t", new[] { ":2" })]
    public void Finds_placeholders_as_Npgsql_does(string sql, string[] expected) =>
        Names(sql).Should().Equal(expected);

    // ADR 0004 D3: a SqlSource's base lists its columns; a '*' is a select item only where a multiplication would need
    // its right operand.
    [Theory]
    [InlineData("select * from t", true)]
    [InlineData("select t.*, u.id from t join u on u.t = t.id", true)]
    [InlineData("select a, * from t", true)]
    [InlineData("select *", true)]
    [InlineData("select * \n  from t", true)]
    [InlineData("select a * b from t", false)]
    [InlineData("select 2 * 3, count(*) from t", false)]
    [InlineData("select x from (select * from t) q", false)]
    [InlineData("select '*', \"*\" from t -- *", false)]
    public void Finds_a_top_level_star(string sql, bool star) =>
        PgSqlText.Scan(sql).Statements.Single().HasTopLevelStar.Should().Be(star);

    [Fact]
    public void Splits_statements_at_top_level_semicolons_only()
    {
        var statements = PgSqlText.Scan("insert into t values (@a); select ';' as x; ; do $$ begin perform 1; end $$;").Statements;
        statements.Should().HaveCount(3);
        statements[0].ReturnsRows.Should().BeFalse();
        statements[1].ReturnsRows.Should().BeTrue();
        statements[2].ReturnsRows.Should().BeFalse();
    }

    [Theory]
    [InlineData("select 1", true)]
    [InlineData("insert into t (a) values (1)", false)]
    [InlineData("insert into t (a) values (1) returning id", true)]
    [InlineData("update t set a = 1 where id = (select max(id) from u returning_table)", false)]
    [InlineData("with x as (select 1) update t set a = 1", false)]
    [InlineData("with x as (delete from t returning id) select count(*) from x", true)]
    [InlineData("with recursive r(n) as (select 1 union all select n + 1 from r) select n from r", true)]
    [InlineData("delete from t where id = @id returning *", true)]
    [InlineData("call p(@a)", false)]
    public void Knows_whether_a_statement_returns_rows(string sql, bool rows) =>
        PgSqlText.Scan(sql).Statements.Single().ReturnsRows.Should().Be(rows);

    [Theory]
    [InlineData("select a.x from a left join b on b.id = a.id", true)]
    [InlineData("select a.x from a left outer join b on true", true)]
    [InlineData("select x from (select a.x from a full join b on true) s", true)]
    [InlineData("select a.x from a join b on true", false)]
    [InlineData("select a, count(*) from t group by rollup (a)", true)]
    [InlineData("select a, count(*) from t group by grouping sets ((a), ())", true)]
    [InlineData("select 'left join' from t", false)]
    public void Knows_when_table_columns_may_be_null(string sql, bool mayNull) =>
        PgSqlText.Scan(sql).Statements.Single().MayNullTableColumns.Should().Be(mayNull);

    [Theory]
    [InlineData("select 1 -- c\rwhere x = @a", new[] { "@a" })]
    [InlineData("select E'a'\n'\\'' , @a", new[] { "@a" })]
    [InlineData("select E'a' '@b', @a", new[] { "@a" })]
    public void Reads_comments_and_escaped_strings_as_Npgsql_does(string sql, string[] expected) =>
        Names(sql).Should().Equal(expected);

    [Fact]
    public void Npgsql_s_own_misreading_is_found_not_followed_silently()
    {
        // Npgsql starts E'…' after a digit (x1e'\' swallows @a), PostgreSQL reads a name and a plain string.
        var scan = PgSqlText.Scan("select x1e'\\', @a");
        scan.Statements.SelectMany(s => s.Placeholders).Should().BeEmpty("that is how Npgsql reads it");
        scan.Ambiguities.Should().ContainSingle().Which.Should().Contain("escaped string");
    }

    // Found by the final security review: PostgreSQL reads $€a$ … $€a$ as a string, so @id after it would be code to
    // PostgreSQL but inside '…' to Npgsql (and stay unbound: the absolute value of a column instead of the parameter).
    [Theory]
    [InlineData("select $€a$ ' $€a$ as a, @id as b -- '\nfrom t where id = @id")]
    [InlineData("select $a€$ x $a€$, @id")]
    [InlineData("select a[1:e'\\'] from t where @id = 1")]
    public void Spellings_only_PostgreSQL_reads_as_a_string_are_ambiguous(string sql) =>
        PgSqlText.Scan(sql).Ambiguities.Should().NotBeEmpty();

    [Fact]
    public void Rewrites_to_positional_placeholders_as_Npgsql_numbers_them()
    {
        const string sql = "select a from t where a = @b and c = @a and d = @B and e = @x; ";
        var scan = PgSqlText.Scan(sql);
        var (text, order) = PgSqlText.ToPositional(sql, scan.Statements.Single(), ["a", "b"]);
        text.Should().Be("select a from t where a = $1 and c = $2 and d = $1 and e = @x");
        order.Should().Equal("b", "a");
    }

    [Theory]
    [InlineData("select * from t where id = $1", true)]
    [InlineData("select * from t where a = @a and b = $2", true)]
    [InlineData("select '$1', $$ $2 $$, \"a$1\" from t", false)]
    [InlineData("select col$1 from t", false)]
    public void Detects_unquoted_positional_placeholders(string sql, bool expected) =>
        PgSqlText.Scan(sql).Statements.Single().HasPositionalPlaceholder.Should().Be(expected);
}
