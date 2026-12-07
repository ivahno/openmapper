using System;
using System.Linq;
using FluentAssertions;
using OpenAutoMapper.Sql.Generators;
using Xunit;

namespace OpenAutoMapper.Sql.Postgres.Generator.Tests;

/// <summary>
/// The build checks columns with the generator's PostgreSQL rules (PgTypes), the schema checks with the runtime's
/// (PostgresSchemaDescriber.Fits): they must agree, or a query the build accepted fails the schema check, or the reverse.
/// </summary>
public sealed class TypeRuleConsistencyTests
{
    private static readonly string[] _types =
    [
        "boolean", "smallint", "integer", "bigint", "numeric", "numeric(12,2)", "real", "double precision", "text",
        "character varying", "character varying(20)", "character(3)", "name", "citext", "json", "jsonb", "xml", "uuid",
        "bytea", "date", "time without time zone", "timestamp without time zone", "timestamp with time zone", "interval",
        "xid", "oid", "xid8", "shop.status", "point",
    ];

    [Fact]
    public void The_generator_and_the_schema_check_agree_on_every_type_and_kind()
    {
        var describer = new PostgresSchemaDescriber(new PostgresSession(new Npgsql.NpgsqlConnection()));
        var kinds = Enum.GetValues<ClrKind>().Where(k => k is not (ClrKind.Unsupported or ClrKind.Array or ClrKind.TableOfInt32 or ClrKind.TableOfInt64 or ClrKind.TableOfGuid or ClrKind.TableOfRecords));
        foreach (var type in _types)
        {
            foreach (var kind in kinds)
            {
                describer.Fits(type, kind.ToString()).Should().Be(PgTypes.Fits(type, kind, ClrKind.Unsupported), $"{type} into {kind}");
            }

            // An array fits an array member in both (the schema check doesn't see the element kind).
            describer.Fits(type + "[]", "Array").Should().BeTrue();
        }
    }

    [Fact]
    public void Every_type_a_parameter_is_sent_as_is_one_the_rules_know()
    {
        foreach (var kind in Enum.GetValues<ClrKind>())
        {
            if (PgTypes.Scalar(kind) is { } scalar)
            {
                PgTypes.Known(scalar.Name).Should().BeTrue(scalar.Name);
            }
        }
    }
}
