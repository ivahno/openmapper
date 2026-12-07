using System;
using System.Linq;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using OpenAutoMapper.Sql.Generators;
using Xunit;

namespace OpenAutoMapper.Sql.SqlServer.Generator.Tests;

/// <summary>
/// The build checks columns with the generator's rules; the schema check with the runtime describer's.
/// They must agree, or a query the build accepted would fail the schema check (or the reverse).
/// </summary>
public sealed class TypeRuleConsistencyTests
{
    private static readonly string[] _types =
    [
        "bit", "tinyint", "smallint", "int", "bigint", "decimal(12,2)", "numeric(9,3)", "money", "smallmoney", "float", "real",
        "char(3)", "varchar(20)", "nchar(5)", "nvarchar(max)", "text", "ntext", "xml", "date", "datetime", "datetime2(7)",
        "smalldatetime", "datetimeoffset(7)", "time(0)", "uniqueidentifier", "binary(8)", "varbinary(max)", "image", "rowversion", "timestamp",
    ];

    private static readonly string[] _enumUnderlyings = ["byte", "short", "int", "long"];

    [Fact]
    public void Generator_and_runtime_agree_on_every_type_and_kind()
    {
        var runtime = new SqlServerSchemaDescriber(new SqlServerSession(new SqlConnection()));
        var kinds = Enum.GetValues<ClrKind>().Where(k => k is not (ClrKind.Unsupported or ClrKind.Enum) && !k.ToString().StartsWith("TableOf", StringComparison.Ordinal));

        foreach (var type in _types)
        {
            StoreType.TryParse(type, out var parsed).Should().BeTrue(type);
            foreach (var kind in kinds)
            {
                runtime.Fits(type, kind.ToString()).Should().Be(parsed.Fits(kind), $"{type} -> {kind}");
            }

            // An enum with the matching underlying type at build time; any integer at runtime (the registry says "Enum").
            var buildEnum = _enumUnderlyings.Any(u => parsed.Fits(ClrKind.Enum, u));
            runtime.Fits(type, "Enum").Should().Be(buildEnum, $"{type} -> Enum");
        }
    }
}
