using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace OpenAutoMapper.Sql.SqlServer.Generator;

/// <summary>
/// Writes the bodies of [Sql] partial methods for SQL Server (ADR 0001, ADR 0002). Inputs are C# only:
/// the SQL literal, the method signature and the table-keyed metadata attributes of this project and
/// of referenced projects that carry [assembly: SqlMetadata].
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class SqlServerGenerator : IIncrementalGenerator
{
    private const string SqlAttribute = "OpenAutoMapper.Sql.SqlAttribute";
    private const string SqlReaderAttribute = "OpenAutoMapper.Sql.SqlReaderAttribute";
    private const string SqlColumnAttribute = "OpenAutoMapper.Sql.SqlColumnAttribute";
    private const string SqlDefaultSchemaAttribute = "OpenAutoMapper.Sql.SqlDefaultSchemaAttribute";
    private const string SqlMetadataAttribute = "OpenAutoMapper.Sql.SqlMetadataAttribute";
    private const string SqlParamAttribute = "OpenAutoMapper.Sql.SqlParamAttribute";
    private const string SqlIgnoreAttribute = "OpenAutoMapper.Sql.SqlIgnoreAttribute";

    private static readonly SymbolDisplayFormat _typeFormat = SymbolDisplayFormat.FullyQualifiedFormat
        .AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var methods = context.SyntaxProvider.ForAttributeWithMetadataName(
                SqlAttribute,
                static (node, _) => node is MethodDeclarationSyntax,
                static (ctx, ct) => MethodReader.Read(ctx, isReader: false, ct))
            .Where(static m => m is not null)
            .Select(static (m, _) => m!)
            .WithTrackingName("SqlMethods");

        var readers = context.SyntaxProvider.ForAttributeWithMetadataName(
                SqlReaderAttribute,
                static (node, _) => node is MethodDeclarationSyntax,
                static (ctx, ct) => MethodReader.Read(ctx, isReader: true, ct))
            .Where(static m => m is not null)
            .Select(static (m, _) => m!)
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

    /// <summary>Reads one [Sql] method into a <see cref="MethodModel"/>, validating its shape.</summary>
    private static class MethodReader
    {
        public static MethodModel? Read(GeneratorAttributeSyntaxContext ctx, bool isReader, CancellationToken cancellationToken)
        {
            if (ctx.TargetSymbol is not IMethodSymbol method)
            {
                return null;
            }

            var location = LocationInfo.From(ctx.Attributes[0].ApplicationSyntaxReference?.GetSyntax(cancellationToken).GetLocation() ?? method.Locations.FirstOrDefault());
            var errors = new List<DiagnosticInfo>();
            var queryName = QueryName(method);
            void Shape(string reason) => errors.Add(DiagnosticInfo.Create(SqlDiagnostics.InvalidMethod, location, queryName, reason));

            var sql = ctx.Attributes[0].ConstructorArguments.FirstOrDefault().Value as string ?? "";

            // Both attributes on one method: the [Sql] pipeline reports it; the reader pipeline stays out,
            // or both would add a source with the same name and fail the whole generator.
            var hasBoth = method.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == (isReader ? SqlAttribute : SqlReaderAttribute));
            if (isReader && hasBoth)
            {
                return null;
            }

            if (hasBoth)
            {
                Shape("[Sql] and [SqlReader] can't be combined; use [Sql] for SQL written in code and [SqlReader] for SQL built at runtime");
            }

            // ADR 0001 D5: the SQL is a literal where it is declared (raw and verbatim literals count).
            var sqlIsLiteral = isReader
                || ctx.Attributes[0].ApplicationSyntaxReference?.GetSyntax(cancellationToken) is AttributeSyntax { ArgumentList.Arguments.Count: 1 } attribute
                    && attribute.ArgumentList.Arguments[0].Expression.IsKind(SyntaxKind.StringLiteralExpression);

            if (!method.IsPartialDefinition || method.PartialImplementationPart is not null && !IsGenerated(method.PartialImplementationPart))
            {
                Shape("must be a partial method declaration without a body");
            }

            if (method.IsGenericMethod)
            {
                Shape("generic methods are not supported");
            }

            var typeDeclarations = new List<string>();
            for (var type = method.ContainingType; type is not null; type = type.ContainingType)
            {
                if (type.IsGenericType)
                {
                    Shape($"containing type '{type.Name}' is generic, which is not supported");
                }

                if (!type.DeclaringSyntaxReferences.Any(r => r.GetSyntax(cancellationToken) is TypeDeclarationSyntax t && t.Modifiers.Any(SyntaxKind.PartialKeyword)))
                {
                    Shape($"containing type '{type.Name}' must be partial");
                }

                typeDeclarations.Insert(0, TypeKeyword(type) + " " + type.Name);
            }

            var parameters = method.Parameters;
            string sessionName = "", cancellationName = "";
            if (isReader && (parameters.Length != 2 || !IsCommandType(parameters[0].Type) || parameters[1].Type.ToDisplayString() != "System.Threading.CancellationToken"))
            {
                Shape("a [SqlReader] method takes the command (DbCommand or SqlCommand) and a CancellationToken");
            }
            else if (!isReader && (parameters.Length < 2
                || !IsSessionType(parameters[0].Type)
                || parameters[parameters.Length - 1].Type.ToDisplayString() != "System.Threading.CancellationToken"))
            {
                Shape("the first parameter must be an ISqlSession (or SqlServerSession) and the last a CancellationToken");
            }
            else
            {
                sessionName = parameters[0].Name;
                cancellationName = parameters[parameters.Length - 1].Name;
            }

            if (parameters.Any(p => p.RefKind != RefKind.None))
            {
                Shape("ref/out/in parameters are not supported");
            }

            var parameterModels = new List<ParameterModel>();
            for (var i = 1; i < parameters.Length - 1; i++)
            {
                parameterModels.Add(ReadParameter(parameters[i]));
            }

            var (kind, elementType, element, nullableRequired) = ReadReturn(method.ReturnType, Shape);
            if (isReader && kind == ReturnKind.Execute)
            {
                Shape("a [SqlReader] method returns rows or a scalar: Task<T?>, Task<IReadOnlyList<T>> or Task<scalar>");
            }

            // ADR 0001 D5: always a body. With a shape error the body throws, when one can be written.
            var canStub = method.IsPartialDefinition && method.PartialImplementationPart is null && !method.IsGenericMethod
                && Containing(method).All(t => !t.IsGenericType && t.DeclaringSyntaxReferences.Any(r => r.GetSyntax(cancellationToken) is TypeDeclarationSyntax d && d.Modifiers.Any(SyntaxKind.PartialKeyword)));

            // The implementing part repeats the declaration's modifiers (static, virtual, new, ...) and
            // its parameter modifiers ("this" of an extension method, "params"), but not default values.
            var modifiers = string.Join(" ", ((MethodDeclarationSyntax)ctx.TargetNode).Modifiers.Select(m => m.Text));
            var signature = $"{modifiers} {method.ReturnType.ToDisplayString(_typeFormat)} {Escape(method.Name)}("
                + string.Join(", ", parameters.Select((p, i) => $"{(i == 0 && method.IsExtensionMethod ? "this " : "")}{RefKindText(p.RefKind)}{(p.IsParams ? "params " : "")}{p.Type.ToDisplayString(_typeFormat)} {Escape(p.Name)}")) + ")";

            var hint = $"{method.ContainingType.ToDisplayString().Replace('<', '_').Replace('>', '_')}.{method.Name}.{StableHash(signature):x8}.g.cs";
            var ns = method.ContainingNamespace.IsGlobalNamespace ? null : method.ContainingNamespace.ToDisplayString();

            return new MethodModel(
                queryName,
                hint,
                EquatableArray<string>.From(typeDeclarations),
                ns,
                signature,
                sql,
                kind,
                elementType,
                element,
                nullableRequired,
                sessionName,
                cancellationName,
                EquatableArray<ParameterModel>.From(parameterModels),
                EquatableArray<DiagnosticInfo>.From(errors),
                location,
                ctx.SemanticModel.GetNullableContext(ctx.TargetNode.SpanStart).AnnotationsEnabled(),
                isReader,
                sqlIsLiteral,
                canStub);
        }

        private static bool IsGenerated(IMethodSymbol implementation) =>
            implementation.DeclaringSyntaxReferences.All(r => r.SyntaxTree.FilePath.EndsWith(".g.cs", StringComparison.Ordinal));

        // A shape error still gets a (throwing) body, whose signature must match the declaration's.
        private static string RefKindText(RefKind kind) =>
            kind switch
            {
                RefKind.Ref => "ref ",
                RefKind.Out => "out ",
                RefKind.In => "in ",
                RefKind.RefReadOnlyParameter => "ref readonly ",
                _ => "",
            };

        private static IEnumerable<INamedTypeSymbol> Containing(IMethodSymbol method)
        {
            for (var type = method.ContainingType; type is not null; type = type.ContainingType)
            {
                yield return type;
            }
        }

        private static bool IsCommandType(ITypeSymbol type)
        {
            var name = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat.WithMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.None));
            return name is "global::System.Data.Common.DbCommand" or "global::Microsoft.Data.SqlClient.SqlCommand";
        }

        private static bool IsSessionType(ITypeSymbol type)
        {
            var name = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat.WithMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.None));
            return name is "global::OpenAutoMapper.Sql.ISqlSession" or "global::OpenAutoMapper.Sql.SqlServer.SqlServerSession";
        }

        private static ParameterModel ReadParameter(IParameterSymbol parameter)
        {
            var sqlParam = parameter.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == SqlParamAttribute);
            var storeType = sqlParam?.ConstructorArguments.FirstOrDefault().Value as string;
            var isTable = sqlParam?.NamedArguments.FirstOrDefault(n => n.Key == "IsTableType").Value.Value as bool? ?? false;
            var (kind, typeName, nullable, _, underlying) = Classify(parameter.Type);
            if (kind == ClrKind.Unsupported && TableElement(parameter.Type) is { } tableKind)
            {
                kind = tableKind;
            }

            return new ParameterModel(parameter.Name, kind, typeName, nullable, storeType, isTable, underlying);
        }

        private static ClrKind? TableElement(ITypeSymbol type)
        {
            ITypeSymbol? element = type switch
            {
                IArrayTypeSymbol array => array.ElementType,
                INamedTypeSymbol named when named.IsGenericType && named.TypeArguments.Length == 1
                    && named.ConstructedFrom.ToDisplayString() is "System.Collections.Generic.IEnumerable<T>" or "System.Collections.Generic.IReadOnlyList<T>"
                        or "System.Collections.Generic.IReadOnlyCollection<T>" or "System.Collections.Generic.List<T>" => named.TypeArguments[0],
                _ => null,
            };

            return element?.ToDisplayString() switch
            {
                "int" => ClrKind.TableOfInt32,
                "long" => ClrKind.TableOfInt64,
                "System.Guid" => ClrKind.TableOfGuid,
                "Microsoft.Data.SqlClient.Server.SqlDataRecord" => ClrKind.TableOfRecords,
                _ => null,
            };
        }

        private static (ReturnKind Kind, string? ElementType, ElementModel? Element, bool NullableRequired) ReadReturn(ITypeSymbol returnType, Action<string> shape)
        {
            if (returnType is not INamedTypeSymbol named || named.ContainingNamespace?.ToDisplayString() != "System.Threading.Tasks" || named.Name != "Task")
            {
                shape("the return type must be Task, Task<T?>, Task<IReadOnlyList<T>> or Task<scalar>");
                return (ReturnKind.None, null, null, false);
            }

            if (named.TypeArguments.Length == 0)
            {
                return (ReturnKind.Execute, null, null, false);
            }

            var argument = named.TypeArguments[0];
            if (argument is INamedTypeSymbol list && list.IsGenericType && list.ConstructedFrom.ToDisplayString() == "System.Collections.Generic.IReadOnlyList<T>")
            {
                var elementSymbol = list.TypeArguments[0];
                var listElement = ReadElement(elementSymbol, shape);
                return (ReturnKind.List, elementSymbol.ToDisplayString(_typeFormat), listElement, false);
            }

            var element = ReadElement(argument, shape);
            if (element is null)
            {
                return (ReturnKind.None, null, null, false);
            }

            if (!element.IsRow)
            {
                // ExecuteScalar yields null for no rows: a reference-type scalar must say so.
                var scalarNullableRequired = argument.IsReferenceType && argument.NullableAnnotation == NullableAnnotation.NotAnnotated;
                return (ReturnKind.Scalar, argument.ToDisplayString(_typeFormat), element, scalarNullableRequired);
            }

            var nullableRequired = argument.NullableAnnotation == NullableAnnotation.NotAnnotated;
            return (ReturnKind.FirstOrDefault, argument.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(_typeFormat), element, nullableRequired);
        }

        private static ElementModel? ReadElement(ITypeSymbol type, Action<string> shape)
        {
            var (kind, typeName, nullable, _, _) = Classify(type);
            if (kind != ClrKind.Unsupported)
            {
                return new ElementModel(typeName, false, false, EquatableArray<MemberModel>.Empty, kind, nullable);
            }

            if (type is not INamedTypeSymbol row || row.IsValueType || row.TypeKind != TypeKind.Class)
            {
                shape($"'{type.ToDisplayString()}' is not a supported result type (use a class or record, or a scalar)");
                return null;
            }

            var members = new List<MemberModel>();
            var parameterless = row.InstanceConstructors.Any(c => c.Parameters.Length == 0 && c.DeclaredAccessibility == Microsoft.CodeAnalysis.Accessibility.Public);
            if (parameterless)
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                for (var current = row; current is not null && current.SpecialType != SpecialType.System_Object; current = current.BaseType)
                {
                    foreach (var property in current.GetMembers().OfType<IPropertySymbol>())
                    {
                        if (property.IsStatic || property.IsIndexer || property.SetMethod is null
                            || property.SetMethod.DeclaredAccessibility != Microsoft.CodeAnalysis.Accessibility.Public
                            || property.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == SqlIgnoreAttribute)
                            || !seen.Add(property.Name))
                        {
                            continue;
                        }

                        members.Add(Member(property.Name, property.Type));
                    }
                }

                return new ElementModel(row.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(_typeFormat), true, false, EquatableArray<MemberModel>.From(members), ClrKind.Unsupported, false);
            }

            var constructor = row.InstanceConstructors
                .Where(c => c.DeclaredAccessibility == Microsoft.CodeAnalysis.Accessibility.Public)
                .OrderByDescending(c => c.Parameters.Length)
                .FirstOrDefault();
            if (constructor is null)
            {
                shape($"'{row.Name}' has no public constructor");
                return null;
            }

            foreach (var parameter in constructor.Parameters)
            {
                var ignored = parameter.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == SqlIgnoreAttribute);
                members.Add(Member(parameter.Name, parameter.Type, ignored, parameter.HasExplicitDefaultValue));
            }

            return new ElementModel(row.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(_typeFormat), true, true, EquatableArray<MemberModel>.From(members), ClrKind.Unsupported, false);
        }

        private static MemberModel Member(string name, ITypeSymbol type, bool isIgnored = false, bool hasDefaultValue = false)
        {
            var (kind, typeName, nullable, known, _) = Classify(type);
            return new MemberModel(name, kind, typeName, nullable, known, isIgnored, hasDefaultValue);
        }

        /// <summary>Kind, non-nullable type name, nullability, whether nullability is known, enum underlying type.</summary>
        internal static (ClrKind Kind, string TypeName, bool Nullable, bool NullableKnown, string? EnumUnderlying) Classify(ITypeSymbol type)
        {
            if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullableType)
            {
                var inner = Classify(nullableType.TypeArguments[0]);
                return (inner.Kind, inner.TypeName, true, true, inner.EnumUnderlying);
            }

            var annotation = type.NullableAnnotation;
            var referenceNullable = annotation != NullableAnnotation.NotAnnotated;
            var referenceKnown = annotation != NullableAnnotation.None;
            var typeName = type.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(_typeFormat);

            if (type is IArrayTypeSymbol { ElementType.SpecialType: SpecialType.System_Byte })
            {
                return (ClrKind.Bytes, "byte[]", referenceNullable, referenceKnown, null);
            }

            if (type.TypeKind == TypeKind.Enum && type is INamedTypeSymbol enumType)
            {
                var underlying = enumType.EnumUnderlyingType?.SpecialType switch
                {
                    SpecialType.System_Byte => "byte",
                    SpecialType.System_Int16 => "short",
                    SpecialType.System_Int32 => "int",
                    SpecialType.System_Int64 => "long",
                    _ => null,
                };
                return (underlying is null ? ClrKind.Unsupported : ClrKind.Enum, typeName, false, true, underlying);
            }

            var kind = type.SpecialType switch
            {
                SpecialType.System_Boolean => ClrKind.Boolean,
                SpecialType.System_Byte => ClrKind.Byte,
                SpecialType.System_Int16 => ClrKind.Int16,
                SpecialType.System_Int32 => ClrKind.Int32,
                SpecialType.System_Int64 => ClrKind.Int64,
                SpecialType.System_Decimal => ClrKind.Decimal,
                SpecialType.System_Double => ClrKind.Double,
                SpecialType.System_Single => ClrKind.Single,
                SpecialType.System_String => ClrKind.String,
                SpecialType.System_DateTime => ClrKind.DateTime,
                _ => type.ToDisplayString() switch
                {
                    "System.DateOnly" => ClrKind.DateOnly,
                    "System.DateTimeOffset" => ClrKind.DateTimeOffset,
                    "System.TimeSpan" => ClrKind.TimeSpan,
                    "System.TimeOnly" => ClrKind.TimeOnly,
                    "System.Guid" => ClrKind.Guid,
                    _ => ClrKind.Unsupported,
                },
            };

            return type.IsReferenceType ? (kind, typeName, referenceNullable, referenceKnown, null) : (kind, typeName, false, true, null);
        }

        private static string TypeKeyword(INamedTypeSymbol type) =>
            type.IsRecord
                ? type.IsValueType ? "partial record struct" : "partial record"
                : type.TypeKind == TypeKind.Struct ? "partial struct" : type.TypeKind == TypeKind.Interface ? "partial interface" : "partial class";


        private static string QueryName(IMethodSymbol method) => method.ContainingType.ToDisplayString() + "." + method.Name;

        private static string Escape(string name) => SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None ? "@" + name : name;

        private static uint StableHash(string text)
        {
            unchecked
            {
                var hash = 2166136261u;
                foreach (var c in text)
                {
                    hash = (hash ^ c) * 16777619u;
                }

                return hash;
            }
        }
    }
}
