using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using FluentAssertions;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace OpenAutoMapper.Sql.Postgres.Generator.Tests;

/// <summary>
/// The generator rewrites a single statement's placeholders to $n at build time and sends the result as it is, so what
/// it reads as a placeholder must be exactly what Npgsql reads as one. This compares the two on random text built from
/// the characters where lexers disagree (quotes, dollar tags, comments, escapes, semicolons, prefixes): every input the
/// generator accepts (no OMSQL001) must split into the statements Npgsql splits it into, rewrite to Npgsql's text and
/// bind Npgsql's parameters in Npgsql's order. Npgsql's parser is internal: it is reached by reflection, and the test
/// fails loudly if that shape changes. Npgsql 9.0.4 (net8.0) and 10.0.3 have the same parser.
/// </summary>
public sealed class NpgsqlParityTests(ITestOutputHelper output)
{
    private static readonly string[] _parameters = ["a", "b", "c.d", "é1"];

    private static readonly string[] _pieces =
    [
        "@a", "@b", "@A", ":a", ":b", "@c.d", "@c", "@é1", "@", "@@a", "::", ":", "a", "b", "x1", "1", "_", "é", "$1", "$",
        "$$", "$t$", "$T$", "$t", "'", "''", "\"", "E'", "e'", "U&'", "B'", "\\", "\\'", "--", "/*", "*/", "/", "*", "-",
        ";", "(", ")", " ", " ", "\n", "\r", "\t", "select ", "insert into t values (", "->>", "?", "[", "]", ",", "=",
    ];

    private static readonly Type _parser = typeof(NpgsqlCommand).Assembly.GetType("Npgsql.SqlQueryParser", throwOnError: true)!;

    private static readonly MethodInfo _parse = _parser.GetMethod(
        "ParseRawQuery", BindingFlags.Instance | BindingFlags.NonPublic, null, [typeof(NpgsqlCommand), typeof(bool), typeof(bool)], null)
        ?? throw new MissingMethodException("Npgsql.SqlQueryParser.ParseRawQuery(NpgsqlCommand, bool, bool)");

    private static readonly PropertyInfo _batch = Property(typeof(NpgsqlCommand), "InternalBatchCommands");

    private static readonly PropertyInfo _final = Property(typeof(NpgsqlBatchCommand), "FinalCommandText");

    private static readonly PropertyInfo _positional = Property(typeof(NpgsqlBatchCommand), "PositionalParameters");

    [Fact]
    public void Placeholders_and_statements_match_Npgsql_on_random_text()
    {
        var random = new Random(20261207);
        int compared = 0, rejected = 0;
        var mismatches = new List<string>();
        for (var n = 0; n < 60_000 && mismatches.Count < 5; n++)
        {
            var text = new StringBuilder();
            var length = random.Next(1, 24);
            for (var k = 0; k < length; k++)
            {
                text.Append(_pieces[random.Next(_pieces.Length)]);
            }

            var sql = text.ToString();
            var scan = PgSqlText.Scan(sql);
            if (scan.Ambiguities.Count > 0)
            {
                rejected++; // OMSQL001: the generator refuses it.
                continue;
            }

            compared++;
            var ours = scan.Statements.Select(s => Rewrite(sql, s)).ToList();
            var theirs = Npgsql(sql);
            if (!ours.SequenceEqual(theirs))
            {
                mismatches.Add($"{Show(sql)}\n  generator: {string.Join(" | ", ours)}\n  Npgsql:    {string.Join(" | ", theirs)}");
            }
        }

        output.WriteLine($"compared {compared}, rejected as ambiguous {rejected}");
        mismatches.Should().BeEmpty();
        compared.Should().BeGreaterThan(20_000, "most inputs are compared, not rejected");
    }

    [Theory]
    [InlineData("select @a, @A, @b; ; select :b -- @a\r@a")]
    [InlineData("select 1; -- trailing comment")]
    [InlineData("; select @a")]
    [InlineData("select @a;   \n")]
    [InlineData("select $t$@a;$t$, @c.d, @c, @é1")]
    [InlineData("select 1;@b, :a")] // Npgsql reads no placeholder as a statement's first character
    [InlineData("select 1; e@a")]
    public void Chosen_cases_match_Npgsql(string sql)
    {
        var scan = PgSqlText.Scan(sql);
        scan.Ambiguities.Should().BeEmpty();
        scan.Statements.Select(s => Rewrite(sql, s)).Should().Equal(Npgsql(sql));
    }

    [Theory]
    [InlineData("select 1; $$ @a $$")]
    [InlineData("select 1;\n$t$ @a $t$")]
    [InlineData("select 1; E'\\' @a'")]
    public void A_statement_starting_with_a_dollar_quote_or_E_string_after_a_semicolon_is_ambiguous(string sql) =>
        PgSqlText.Scan(sql).Ambiguities.Should().ContainSingle();

    // A statement as the generator would send it: rewritten to $n, with the names bound in order.
    private static string Rewrite(string sql, PgSqlText.Statement statement)
    {
        var (text, order) = PgSqlText.ToPositional(sql, statement, _parameters);
        return Shape(text, order);
    }

    // Npgsql's statements as it would send them (an empty one, which PostgreSQL answers with nothing, left out).
    private static List<string> Npgsql(string sql)
    {
        using var command = new NpgsqlCommand(sql);
        foreach (var name in _parameters)
        {
            command.Parameters.Add(new NpgsqlParameter(name, 1));
        }

        _parse.Invoke(Activator.CreateInstance(_parser, nonPublic: true), [command, true, false]);
        var statements = new List<string>();
        foreach (var statement in (IEnumerable<NpgsqlBatchCommand>)_batch.GetValue(command)!)
        {
            var text = (string)_final.GetValue(statement)!;
            var bound = ((IEnumerable<NpgsqlParameter>)_positional.GetValue(statement)!).Select(p => p.ParameterName).ToList();
            if (bound.Count == 0 && PgSqlText.Scan(text).Statements.Count == 0)
            {
                continue;
            }

            statements.Add(Shape(text, bound));
        }

        return statements;
    }

    private static string Shape(string text, List<string> bound) => Show(text.TrimStart()) + " <= [" + string.Join(",", bound) + "]";

    private static string Show(string text) => text.Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t");

    private static PropertyInfo Property(Type type, string name) =>
        type.GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic) ?? throw new MissingMemberException(type.FullName, name);
}
