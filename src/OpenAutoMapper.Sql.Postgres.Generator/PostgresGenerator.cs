using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using OpenAutoMapper.Sql.Generators;

namespace OpenAutoMapper.Sql.Postgres.Generator;

/// <summary>
/// Writes the bodies of [Sql] partial methods for PostgreSQL (ADR 0003). Inputs are C# only: the SQL literal, the
/// method signature and the descriptions <c>oam sql prepare</c> wrote into the project (<c>[assembly: SqlDescribed]</c>).
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class PostgresGenerator : IIncrementalGenerator
{
    private const string SqlDescribedAttribute = "OpenAutoMapper.Sql.SqlDescribedAttribute";

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        // ADR 0003 D5: a method on ISqlSession is PostgreSQL's unless the SQL Server generator runs too (announced by its
        // package's build property): then it is ambiguous, reported here (OMSQL022) with a throwing body, and the SQL
        // Server generator stays out. A SqlServerSession method is never this generator's.
        var sqlServerGenerator = context.AnalyzerConfigOptionsProvider
            .Select(static (options, _) => options.GlobalOptions.TryGetValue("build_property.OamSqlServerGenerator", out var value) && string.Equals(value, "true", System.StringComparison.OrdinalIgnoreCase))
            .WithTrackingName("PgSqlServerGenerator");

        var methods = context.SyntaxProvider.ForAttributeWithMetadataName(
                SqlNames.SqlAttribute,
                static (node, _) => node is MethodDeclarationSyntax,
                static (ctx, ct) => MethodReader.Read(ctx, isReader: false, PostgresRules.Instance, ct))
            .Where(static m => m is not null && m.Session != SessionKind.SqlServer)
            .Select(static (m, _) => m!)
            .Combine(sqlServerGenerator)
            .Select(static (pair, _) => new RoutedMethod(pair.Left, pair.Left.Session == SessionKind.Neutral && pair.Right))
            .WithTrackingName("PgMethods");

        var readers = context.SyntaxProvider.ForAttributeWithMetadataName(
                SqlNames.SqlReaderAttribute,
                static (node, _) => node is MethodDeclarationSyntax,
                static (ctx, ct) => MethodReader.Read(ctx, isReader: true, PostgresRules.Instance, ct))
            .Where(static m => m is not null && m.Session != SessionKind.SqlServer)
            .Select(static (m, _) => m!)
            .Combine(sqlServerGenerator)
            .Select(static (pair, _) => new RoutedMethod(pair.Left, pair.Left.Session == SessionKind.Neutral && pair.Right))
            .WithTrackingName("PgReaders");

        var descriptions = context.SyntaxProvider.ForAttributeWithMetadataName(
                SqlDescribedAttribute,
                static (node, _) => node is CompilationUnitSyntax,
                static (ctx, _) => EquatableArray<DescriptionModel>.From(ctx.Attributes.Select(ReadDescription).Where(d => d is not null).Select(d => d!)))
            .Collect()
            .Select(static (files, _) => new DescriptionIndex(EquatableArray<DescriptionModel>.From(files.SelectMany(f => f.Items))))
            .WithTrackingName("PgDescriptions");

        // One lookup per method; a changed description re-emits only the methods whose description changed.
        var emitInputs = methods
            .Combine(descriptions)
            .Select(static (pair, _) => (Routed: pair.Left, Description: pair.Right.Find(pair.Left.Method.QueryName)))
            .WithTrackingName("PgEmitInput");

        context.RegisterSourceOutput(emitInputs, static (spc, input) => PostgresEmitter.Emit(spc, input.Routed.Method, input.Routed.Ambiguous, input.Description));
        context.RegisterSourceOutput(readers, static (spc, routed) => PostgresEmitter.Emit(spc, routed.Method, routed.Ambiguous, null));
    }

    private static DescriptionModel? ReadDescription(AttributeData attribute)
    {
        var args = attribute.ConstructorArguments;
        if (args.Length != 2 || args[0].Value is not string name || args[1].Value is not string key)
        {
            return null;
        }

        string[] Strings(string property)
        {
            var value = attribute.NamedArguments.FirstOrDefault(n => n.Key == property).Value;
            return value.Kind == TypedConstantKind.Array ? value.Values.Select(v => v.Value as string ?? "").ToArray() : System.Array.Empty<string>();
        }

        var names = Strings("ColumnNames");
        var types = Strings("ColumnTypes");
        var nullability = Strings("ColumnNullability");
        if (types.Length != names.Length || nullability.Length != names.Length)
        {
            return null;
        }

        var columns = names.Select((n, i) => new DescribedColumn(n, types[i], nullability[i] switch
        {
            "not null" => false,
            "null" => (bool?)true,
            _ => null,
        }));
        return new DescriptionModel(name, key, EquatableArray<DescribedColumn>.From(columns));
    }
}

/// <summary>A method and whether its provider is ambiguous (ISqlSession with both providers referenced).</summary>
internal sealed record RoutedMethod(MethodModel Method, bool Ambiguous);

/// <summary>A result column as the database described it; <see cref="Nullable"/> is null when it can't tell.</summary>
internal sealed record DescribedColumn(string Name, string Type, bool? Nullable);

/// <summary>One [assembly: SqlDescribed]: the query's name, the key it was described for, its result columns.</summary>
internal sealed record DescriptionModel(string Name, string Key, EquatableArray<DescribedColumn> Columns);

internal sealed record DescriptionIndex(EquatableArray<DescriptionModel> Items)
{
    private Dictionary<string, DescriptionModel>? _byName;

    public DescriptionModel? Find(string name)
    {
        var map = System.Threading.Volatile.Read(ref _byName);
        if (map is null)
        {
            map = new Dictionary<string, DescriptionModel>(System.StringComparer.Ordinal);
            foreach (var item in Items.Items)
            {
                map[item.Name] = item;
            }

            map = System.Threading.Interlocked.CompareExchange(ref _byName, map, null) ?? map;
        }

        return map.TryGetValue(name, out var description) ? description : null;
    }

    public bool Equals(DescriptionIndex? other) => other is not null && Items.Equals(other.Items);

    public override int GetHashCode() => Items.GetHashCode();
}
