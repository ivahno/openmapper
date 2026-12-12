using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using OpenAutoMapper.Sql.Generators;

namespace OpenAutoMapper.Sql.SqlServer.Generator;

/// <summary>
/// Writes the bodies of [Sql] partial methods for SQL Server (ADR 0001, ADR 0002). Inputs are C# only:
/// the SQL literal, the method signature and the table-keyed metadata attributes of this project and
/// of referenced projects that carry [assembly: SqlMetadata].
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class SqlServerGenerator : IIncrementalGenerator
{
    private const string SqlColumnAttribute = "OpenAutoMapper.Sql.SqlColumnAttribute";
    private const string SqlDefaultSchemaAttribute = "OpenAutoMapper.Sql.SqlDefaultSchemaAttribute";
    private const string SqlMetadataAttribute = "OpenAutoMapper.Sql.SqlMetadataAttribute";

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        // ADR 0003 D5: a method on ISqlSession is SQL Server's unless the PostgreSQL generator runs too (announced by its
        // package's build property); then the PostgreSQL generator reports OMSQL022. PostgresSession methods are never mine.
        var postgresGenerator = context.AnalyzerConfigOptionsProvider
            .Select(static (options, _) => options.GlobalOptions.TryGetValue("build_property.OamSqlPostgresGenerator", out var value) && string.Equals(value, "true", StringComparison.OrdinalIgnoreCase))
            .WithTrackingName("SqlPostgresGenerator");

        // [assembly: SqlNavigations(…)] (1.3.2): read where it is declared, applied to each method after it is read, so
        // editing it reaches every method and other edits leave them cached.
        var navigationHandling = context.SyntaxProvider.ForAttributeWithMetadataName(
                SqlNames.SqlNavigationsAttribute,
                static (node, _) => node is CompilationUnitSyntax,
                static (ctx, _) => ctx.Attributes.FirstOrDefault()?.ConstructorArguments.FirstOrDefault().Value is int handling ? handling : 0)
            .Collect()
            .Select(static (all, _) => all.IsEmpty ? 0 : all[0])
            .WithTrackingName("SqlNavigations");

        var methods = context.SyntaxProvider.ForAttributeWithMetadataName(
                SqlNames.SqlAttribute,
                static (node, _) => node is MethodDeclarationSyntax,
                static (ctx, ct) => MethodReader.Read(ctx, isReader: false, SqlServerRules.Instance, ct))
            .Where(static m => m is not null)
            .Select(static (m, _) => m!)
            .Combine(navigationHandling)
            .Select(static (pair, _) => MethodReader.ResolveNavigations(pair.Left, pair.Right))
            .Combine(postgresGenerator)
            .Where(static pair => IsMine(pair.Left, pair.Right))
            .Select(static (pair, _) => pair.Left)
            .WithTrackingName("SqlMethods");

        var readers = context.SyntaxProvider.ForAttributeWithMetadataName(
                SqlNames.SqlReaderAttribute,
                static (node, _) => node is MethodDeclarationSyntax,
                static (ctx, ct) => MethodReader.Read(ctx, isReader: true, SqlServerRules.Instance, ct))
            .Where(static m => m is not null)
            .Select(static (m, _) => m!)
            .Combine(navigationHandling)
            .Select(static (pair, _) => MethodReader.ResolveNavigations(pair.Left, pair.Right))
            .Combine(postgresGenerator)
            .Where(static pair => IsMine(pair.Left, pair.Right))
            .Select(static (pair, _) => pair.Left)
            .WithTrackingName("SqlReaders");

        var localColumns = context.SyntaxProvider.ForAttributeWithMetadataName(
                SqlColumnAttribute,
                static (node, _) => node is CompilationUnitSyntax,
                static (ctx, _) => EquatableArray<ColumnModel>.From(ctx.Attributes.Select(ReadColumn).Where(c => c is not null).Select(c => c!)))
            .Collect()
            .WithTrackingName("SqlLocalColumns");

        var localDefaultSchema = context.SyntaxProvider.ForAttributeWithMetadataName(
                SqlDefaultSchemaAttribute,
                static (node, _) => node is CompilationUnitSyntax,
                static (ctx, _) => ctx.Attributes.FirstOrDefault()?.ConstructorArguments.FirstOrDefault().Value as string ?? "dbo")
            .Collect()
            .WithTrackingName("SqlLocalDefaultSchema");

        // Metadata in referenced projects (a Models/Data split): reduced to an equatable model, so the
        // full Compilation never reaches the outputs and unrelated edits stay cached (ADR 0001 D4).
        var referencedMetadata = context.CompilationProvider
            .Select(static (compilation, _) => ReadReferencedMetadata(compilation))
            .WithTrackingName("SqlReferencedMetadata");

        var metadata = localColumns.Combine(localDefaultSchema).Combine(referencedMetadata)
            .Select(static (pair, _) =>
            {
                var ((local, defaults), referenced) = pair;
                var columns = local.SelectMany(c => c.Items).Concat(referenced.Columns.Items).ToImmutableArray();
                var schema = defaults.FirstOrDefault() ?? referenced.DefaultSchema;
                return new MetadataModel(schema, new EquatableArray<ColumnModel>(columns));
            })
            .WithTrackingName("SqlMetadata");

        // Parse and bind per SQL text and metadata only: a method's location moves whenever text above it
        // changes, and that must not re-parse its SQL (an edit to one literal re-parses only that one).
        // Project (Method, BoundSql) before RegisterSourceOutput so editing one SQL literal does not re-emit
        // unaffected methods, and index BoundSql by SQL text for O(1) lookup.
        var bound = methods
            .Select(static (m, _) => m.Sql)
            .WithTrackingName("SqlBindKeys")
            .Combine(metadata)
            .Select(static (pair, _) => SqlBinder.BindSafely(pair.Left, pair.Right))
            .WithTrackingName("SqlBind")
            .Collect()
            .Select(static (items, _) => new BoundSqlIndex(new EquatableArray<BoundSql>(items)));

        var emitInputs = methods
            .Combine(bound)
            .Select(static (pair, _) => (Method: pair.Left, Bind: pair.Right.Find(pair.Left.Sql)))
            .WithTrackingName("SqlEmitInput");

        context.RegisterSourceOutput(emitInputs, static (spc, pair) => SqlEmitter.Emit(spc, pair.Method, pair.Bind));
        context.RegisterSourceOutput(readers, static (spc, method) => SqlEmitter.Emit(spc, method, BoundSql.Reader));
    }

    private static bool IsMine(MethodModel method, bool postgresGenerator) =>
        method.Session == SessionKind.SqlServer || method.Session == SessionKind.Neutral && !postgresGenerator;

    private static ColumnModel? ReadColumn(AttributeData attribute)
    {
        var args = attribute.ConstructorArguments;
        if (args.Length != 4 || args.Any(a => a.Value is not string))
        {
            return null;
        }

        var nullable = attribute.NamedArguments.FirstOrDefault(n => n.Key == "IsNullable").Value.Value as bool? ?? false;
        return new ColumnModel((string)args[0].Value!, (string)args[1].Value!, (string)args[2].Value!, (string)args[3].Value!, nullable);
    }

    private static MetadataModel ReadReferencedMetadata(Compilation compilation)
    {
        var metadataSymbol = compilation.GetTypeByMetadataName(SqlMetadataAttribute);
        if (metadataSymbol is null)
        {
            return MetadataModel.Empty;
        }

        var columnSymbol = compilation.GetTypeByMetadataName(SqlColumnAttribute);
        var defaultSchemaSymbol = compilation.GetTypeByMetadataName(SqlDefaultSchemaAttribute);
        var comparer = SymbolEqualityComparer.Default;

        var columns = new List<ColumnModel>();
        string? schema = null;
        foreach (var assembly in compilation.SourceModule.ReferencedAssemblySymbols)
        {
            var attributes = assembly.GetAttributes();
            var hasMarker = false;
            foreach (var attribute in attributes)
            {
                if (comparer.Equals(attribute.AttributeClass, metadataSymbol))
                {
                    hasMarker = true;
                    break;
                }
            }

            if (!hasMarker)
            {
                continue;
            }

            foreach (var attribute in attributes)
            {
                if (columnSymbol is not null && comparer.Equals(attribute.AttributeClass, columnSymbol) && ReadColumn(attribute) is { } column)
                {
                    columns.Add(column);
                }
                else if (defaultSchemaSymbol is not null && comparer.Equals(attribute.AttributeClass, defaultSchemaSymbol) && attribute.ConstructorArguments.FirstOrDefault().Value is string s)
                {
                    schema ??= s;
                }
            }
        }

        return new MetadataModel(schema ?? "dbo", EquatableArray<ColumnModel>.From(columns));
    }
}
