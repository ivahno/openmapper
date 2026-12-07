using System;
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

        // The descriptions file is machine-written C#: read from syntax, so an edit elsewhere reuses each file's cached
        // result instead of binding every assembly attribute again (ForAttributeWithMetadataName would, per compilation).
        var descriptions = context.SyntaxProvider.CreateSyntaxProvider(
                static (node, _) => node is AttributeListSyntax { Target.Identifier.ValueText: "assembly" } list && list.Attributes.Any(IsSqlDescribed),
                static (ctx, _) => EquatableArray<DescriptionModel>.From(((AttributeListSyntax)ctx.Node).Attributes.Where(IsSqlDescribed).Select(ReadDescription).Where(d => d is not null).Select(d => d!)))
            .Collect()
            .Select(static (lists, _) => new DescriptionIndex(EquatableArray<DescriptionModel>.From(lists.SelectMany(l => l.Items))))
            .WithTrackingName("PgDescriptions");

        // One lookup per method; a changed description re-emits only the methods whose description changed.
        var emitInputs = methods
            .Combine(descriptions)
            .Select(static (pair, _) => (Routed: pair.Left, Description: pair.Right.Find(pair.Left.Method.QueryName)))
            .WithTrackingName("PgEmitInput");

        context.RegisterSourceOutput(emitInputs, static (spc, input) => PostgresEmitter.Emit(spc, input.Routed.Method, input.Routed.Ambiguous, input.Description));
        context.RegisterSourceOutput(readers, static (spc, routed) => PostgresEmitter.Emit(spc, routed.Method, routed.Ambiguous, null));
    }

    // [assembly: SqlDescribed(...)], [assembly: SqlDescribedAttribute(...)], qualified or not.
    private static bool IsSqlDescribed(AttributeSyntax attribute)
    {
        var name = attribute.Name switch
        {
            QualifiedNameSyntax qualified => qualified.Right.Identifier.ValueText,
            AliasQualifiedNameSyntax alias => alias.Name.Identifier.ValueText,
            SimpleNameSyntax simple => simple.Identifier.ValueText,
            _ => "",
        };
        return name is "SqlDescribed" or "SqlDescribedAttribute";
    }

    /// <summary>The attribute's literal arguments; one that isn't literal (not written by oam) is ignored.</summary>
    private static DescriptionModel? ReadDescription(AttributeSyntax attribute)
    {
        var arguments = attribute.ArgumentList?.Arguments ?? default;
        var positional = arguments.Where(a => a.NameEquals is null && a.NameColon is null).Select(a => Text(a.Expression)).ToList();
        if (positional.Count != 2 || positional[0] is not { } name || positional[1] is not { } key)
        {
            return null;
        }

        string[]? Strings(string property)
        {
            var argument = arguments.FirstOrDefault(a => a.NameEquals?.Name.Identifier.ValueText == property);
            if (argument is null)
            {
                return Array.Empty<string>();
            }

            IEnumerable<ExpressionSyntax>? items = argument.Expression switch
            {
                ArrayCreationExpressionSyntax array => array.Initializer?.Expressions ?? default(SeparatedSyntaxList<ExpressionSyntax>),
                ImplicitArrayCreationExpressionSyntax implicitArray => implicitArray.Initializer.Expressions,
                CollectionExpressionSyntax collection => collection.Elements.OfType<ExpressionElementSyntax>().Select(e => e.Expression),
                _ => null,
            };
            var values = items?.Select(Text).ToArray();
            return values is null || values.Any(v => v is null) ? null : values.Select(v => v!).ToArray();
        }

        var names = Strings("ColumnNames");
        var types = Strings("ColumnTypes");
        var nullability = Strings("ColumnNullability");
        if (names is null || types is null || nullability is null || types.Length != names.Length || nullability.Length != names.Length)
        {
            return null;
        }

        var columns = names.Select((n, i) => new DescriptionColumn(n, types[i], nullability[i] switch
        {
            "not null" => false,
            "null" => (bool?)true,
            _ => null,
        }));
        return new DescriptionModel(name, key, EquatableArray<DescriptionColumn>.From(columns));
    }

    private static string? Text(ExpressionSyntax expression) =>
        expression is LiteralExpressionSyntax literal && literal.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.StringLiteralExpression) ? literal.Token.ValueText : null;
}

/// <summary>A method and whether its provider is ambiguous (ISqlSession with both providers referenced).</summary>
internal sealed record RoutedMethod(MethodModel Method, bool Ambiguous);

/// <summary>A result column as the database described it; <see cref="Nullable"/> is null when it can't tell.</summary>
internal sealed record DescriptionColumn(string Name, string Type, bool? Nullable);

/// <summary>One [assembly: SqlDescribed]: the query's name, the key it was described for, its result columns.</summary>
internal sealed record DescriptionModel(string Name, string Key, EquatableArray<DescriptionColumn> Columns);

/// <summary>All descriptions of the project, by query name (built once per change of any description).</summary>
internal sealed class DescriptionIndex : IEquatable<DescriptionIndex>
{
    private readonly Dictionary<string, DescriptionModel> _byName = new(StringComparer.Ordinal);

    public DescriptionIndex(EquatableArray<DescriptionModel> items)
    {
        Items = items;
        foreach (var item in items.Items)
        {
            _byName[item.Name] = item;
        }
    }

    public EquatableArray<DescriptionModel> Items { get; }

    public DescriptionModel? Find(string name) => _byName.TryGetValue(name, out var description) ? description : null;

    public bool Equals(DescriptionIndex? other) => other is not null && Items.Equals(other.Items);

    public override bool Equals(object? obj) => Equals(obj as DescriptionIndex);

    public override int GetHashCode() => Items.GetHashCode();
}
