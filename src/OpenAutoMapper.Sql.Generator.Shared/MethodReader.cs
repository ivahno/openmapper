using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using OpenAutoMapper.OData.Generator;

namespace OpenAutoMapper.Sql.Generators;

/// <summary>What differs between providers when a [Sql] method's signature is read.</summary>
internal interface IProviderRules
{
    /// <summary>The provider's session type, as named in messages ("SqlServerSession").</summary>
    string SessionTypeDisplay { get; }

    /// <summary>The provider's command type, as named in messages ("SqlCommand").</summary>
    string CommandTypeDisplay { get; }

    /// <summary>Whether uint and ulong are scalars (PostgreSQL: xid, xid8); elsewhere they stay unsupported.</summary>
    bool UnsignedIntegers { get; }

    /// <summary>The provider's own session kind: methods on another provider's session type aren't read at all.</summary>
    SessionKind Session { get; }

    /// <summary>
    /// The kind of a collection parameter (a table-valued or array parameter) or, when <paramref name="result"/>, of a
    /// collection member of a result type, and of its elements; null when the provider doesn't take it.
    /// </summary>
    (ClrKind Kind, ClrKind ElementKind)? CollectionKind(ITypeSymbol type, bool result);
}

/// <summary>The provider a [Sql] method's session type names (ADR 0003 D5).</summary>
internal enum SessionKind
{
    Neutral,
    SqlServer,
    Postgres,
}

internal static class SqlNames
{
    public const string SqlAttribute = "OpenAutoMapper.Sql.SqlAttribute";
    public const string SqlReaderAttribute = "OpenAutoMapper.Sql.SqlReaderAttribute";
    public const string SqlParamAttribute = "OpenAutoMapper.Sql.SqlParamAttribute";
    public const string SqlIgnoreAttribute = "OpenAutoMapper.Sql.SqlIgnoreAttribute";
    public const string SqlColumnNameAttribute = "OpenAutoMapper.Sql.SqlColumnNameAttribute";
    public const string DataAnnotationsColumnAttribute = "System.ComponentModel.DataAnnotations.Schema.ColumnAttribute";
    public const string SqlNavigationsAttribute = "OpenAutoMapper.Sql.SqlNavigationsAttribute";
    public const string SqlResultAttribute = "OpenAutoMapper.Sql.SqlResultAttribute";
    public const string SqlStoreTypeAttribute = "OpenAutoMapper.Sql.SqlStoreTypeAttribute";

    public static readonly SymbolDisplayFormat TypeFormat = SymbolDisplayFormat.FullyQualifiedFormat
        .AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);
}

/// <summary>Reads one [Sql] method into a <see cref="MethodModel"/>, validating its shape.</summary>
internal static class MethodReader
{
    public static MethodModel? Read(GeneratorAttributeSyntaxContext ctx, bool isReader, IProviderRules rules, CancellationToken cancellationToken)
    {
        if (ctx.TargetSymbol is not IMethodSymbol method)
        {
            return null;
        }

        // Another provider's method (ADR 0003 D5): its generator reads it; reading it here too would double the work.
        if (method.Parameters.Length > 0 && SessionOf(method.Parameters[0].Type, command: isReader) is { } owner && owner != SessionKind.Neutral && owner != rules.Session)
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
        var hasBoth = method.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == (isReader ? SqlNames.SqlAttribute : SqlNames.SqlReaderAttribute));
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
        var session = SessionKind.Neutral;

        // ADR 0004 D3: a SqlSource<T> runs nothing, so it is synchronous, and its dialect is fixed at build time.
        var isSource = IsSqlSource(method.ReturnType);
        if (isReader && (parameters.Length != 2 || !IsCommandType(parameters[0].Type) || parameters[1].Type.ToDisplayString() != "System.Threading.CancellationToken"))
        {
            Shape($"a [SqlReader] method takes the command (DbCommand or {rules.CommandTypeDisplay}) and a CancellationToken");
        }
        else if (!isReader && isSource)
        {
            if (parameters.Length == 0 || SessionOf(parameters[0].Type, command: false) != rules.Session)
            {
                Shape($"a method returning SqlSource<T> takes {rules.SessionTypeDisplay} first, not ISqlSession, because the SQL dialect is chosen at build time");
            }
            else
            {
                session = rules.Session;
                sessionName = parameters[0].Name;
            }

            if (parameters.Any(p => p.Type.ToDisplayString() == "System.Threading.CancellationToken"))
            {
                Shape("a method returning SqlSource<T> runs nothing, so it takes no CancellationToken");
            }
        }
        else if (!isReader && (parameters.Length < 2
            || !IsSessionType(parameters[0].Type)
            || parameters[parameters.Length - 1].Type.ToDisplayString() != "System.Threading.CancellationToken"))
        {
            Shape($"the first parameter must be an ISqlSession (or {rules.SessionTypeDisplay}) and the last a CancellationToken");
        }
        else
        {
            session = SessionOf(parameters[0].Type, command: isReader) ?? SessionKind.Neutral;
            sessionName = parameters[0].Name;
            cancellationName = parameters[parameters.Length - 1].Name;
        }

        if (parameters.Any(p => p.RefKind != RefKind.None))
        {
            Shape("ref/out/in parameters are not supported");
        }

        var parameterModels = new List<ParameterModel>();
        for (var i = 1; i < parameters.Length - (isSource ? 0 : 1); i++)
        {
            parameterModels.Add(ReadParameter(parameters[i], rules));
        }

        var sqlIgnored = new List<string>();
        var (kind, elementType, element, nullableRequired, isValueTask) = ReadReturn(method.ReturnType, rules, Shape, sqlIgnored);
        foreach (var member in sqlIgnored)
        {
            errors.Add(DiagnosticInfo.Create(SqlDiagnostics.SqlIgnoreOnSource, location, queryName, member, elementType!));
        }

        if (isReader && kind is ReturnKind.Execute or ReturnKind.Source)
        {
            Shape("a [SqlReader] method returns rows or a scalar: Task/ValueTask of T?, IReadOnlyList<T> or scalar");
        }

        // ADR 0001 D5: always a body. With a shape error the body throws, when one can be written.
        var canStub = method.IsPartialDefinition && method.PartialImplementationPart is null && !method.IsGenericMethod
            && Containing(method).All(t => !t.IsGenericType && t.DeclaringSyntaxReferences.Any(r => r.GetSyntax(cancellationToken) is TypeDeclarationSyntax d && d.Modifiers.Any(SyntaxKind.PartialKeyword)));

        // The implementing part repeats the declaration's modifiers (static, virtual, new, ...) and
        // its parameter modifiers ("this" of an extension method, "params"), but not default values.
        var modifiers = string.Join(" ", ((MethodDeclarationSyntax)ctx.TargetNode).Modifiers.Select(m => m.Text));
        var signature = $"{modifiers} {method.ReturnType.ToDisplayString(SqlNames.TypeFormat)} {Escape(method.Name)}("
            + string.Join(", ", parameters.Select((p, i) => $"{(i == 0 && method.IsExtensionMethod ? "this " : "")}{RefKindText(p.RefKind)}{(p.IsParams ? "params " : "")}{p.Type.ToDisplayString(SqlNames.TypeFormat)} {Escape(p.Name)}")) + ")";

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
            canStub,
            session,
            isValueTask);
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

    private static bool IsCommandType(ITypeSymbol type) => SessionOf(type, command: true) is not null;

    private static bool IsSessionType(ITypeSymbol type) => SessionOf(type, command: false) is not null;

    /// <summary>
    /// The provider a session (or [SqlReader] command) type belongs to; null when it is neither. Every generator
    /// accepts every provider's types as a valid shape, and routing decides which one writes the body (ADR 0003 D5).
    /// </summary>
    private static SessionKind? SessionOf(ITypeSymbol type, bool command)
    {
        var name = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat.WithMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.None));
        return (command, name) switch
        {
            (false, "global::OpenAutoMapper.Sql.ISqlSession") or (true, "global::System.Data.Common.DbCommand") => SessionKind.Neutral,
            (false, "global::OpenAutoMapper.Sql.SqlServer.SqlServerSession") or (true, "global::Microsoft.Data.SqlClient.SqlCommand") => SessionKind.SqlServer,
            (false, "global::OpenAutoMapper.Sql.Postgres.PostgresSession") or (true, "global::Npgsql.NpgsqlCommand") => SessionKind.Postgres,
            _ => null,
        };
    }

    private static ParameterModel ReadParameter(IParameterSymbol parameter, IProviderRules rules)
    {
        var sqlParam = parameter.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == SqlNames.SqlParamAttribute);
        var storeType = sqlParam?.ConstructorArguments.FirstOrDefault().Value as string;
        var isTable = sqlParam?.NamedArguments.FirstOrDefault(n => n.Key == "IsTableType").Value.Value as bool? ?? false;
        var (kind, typeName, nullable, _, underlying) = Classify(parameter.Type, rules.UnsignedIntegers);
        var elementKind = ClrKind.Unsupported;
        if (kind == ClrKind.Unsupported && rules.CollectionKind(parameter.Type, result: false) is { } collection)
        {
            (kind, elementKind) = collection;
        }

        var json = !isTable && CollectionElement(parameter.Type) is { } element ? JsonList(element, rules) : null;
        return new ParameterModel(parameter.Name, kind, typeName, nullable, storeType, isTable, underlying, elementKind, json);
    }

    /// <summary>The kinds a list sent as JSON holds, as values or as a row's members (1.4.0 S5).</summary>
    internal static bool IsJsonKind(ClrKind kind) =>
        kind is ClrKind.String or ClrKind.Int32 or ClrKind.Int64 or ClrKind.Decimal or ClrKind.Guid or ClrKind.DateTime or ClrKind.DateOnly;

    /// <summary>A list's element as JSON: a scalar of <see cref="IsJsonKind"/>, or a class or record of such members.</summary>
    private static JsonListModel? JsonList(ITypeSymbol element, IProviderRules rules)
    {
        var (kind, typeName, nullable, _, _) = Classify(element, rules.UnsignedIntegers);
        if (IsJsonKind(kind))
        {
            return new JsonListModel(typeName, kind, nullable, false, EquatableArray<MemberModel>.Empty, null);
        }

        if (element is not INamedTypeSymbol { TypeKind: TypeKind.Class } row || kind != ClrKind.Unsupported)
        {
            return null;
        }

        var members = new List<MemberModel>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? problem = null;

        // [SqlIgnore] on a positional record's parameter (the property it declares doesn't carry the attribute).
        foreach (var constructor in row.InstanceConstructors)
        {
            foreach (var p in constructor.Parameters.Where(p => p.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == SqlNames.SqlIgnoreAttribute)))
            {
                seen.Add(p.Name);
            }
        }

        for (var type = row; type is not null && type.SpecialType != SpecialType.System_Object; type = type.BaseType)
        {
            foreach (var property in type.GetMembers().OfType<IPropertySymbol>())
            {
                if (property.IsStatic || property.IsIndexer || property.GetMethod is null
                    || property.DeclaredAccessibility != Microsoft.CodeAnalysis.Accessibility.Public
                    || property.GetMethod.DeclaredAccessibility != Microsoft.CodeAnalysis.Accessibility.Public
                    || !seen.Add(property.Name)
                    || property.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == SqlNames.SqlIgnoreAttribute))
                {
                    continue;
                }

                var member = Member(property.Name, property.Type, rules, columnName: ColumnNameOf(property));
                if (!IsJsonKind(member.Kind))
                {
                    problem ??= $"member '{property.Name}' of '{row.Name}' is {property.Type.ToDisplayString()}; a row sent as JSON holds string, int, long, decimal, Guid, DateTime and DateOnly members (mark others [SqlIgnore])";
                    continue;
                }

                members.Add(member);
            }
        }

        if (members.Count == 0)
        {
            problem ??= $"'{row.Name}' has no public readable member to send";
        }

        return new JsonListModel(row.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(SqlNames.TypeFormat), ClrKind.Unsupported, false, true, EquatableArray<MemberModel>.From(members), problem);
    }

    /// <summary>The element type of an array or of a generic list or sequence, or null.</summary>
    internal static ITypeSymbol? CollectionElement(ITypeSymbol type) =>
        type switch
        {
            IArrayTypeSymbol array => array.ElementType,
            INamedTypeSymbol named when named.IsGenericType && named.TypeArguments.Length == 1
                && named.ConstructedFrom.ToDisplayString() is "System.Collections.Generic.IEnumerable<T>" or "System.Collections.Generic.IReadOnlyList<T>"
                    or "System.Collections.Generic.IReadOnlyCollection<T>" or "System.Collections.Generic.List<T>" => named.TypeArguments[0],
            _ => null,
        };

    private static bool IsSqlSource(ITypeSymbol type) =>
        type is INamedTypeSymbol { Name: "SqlSource", TypeArguments.Length: 1 } named && named.ContainingNamespace?.ToDisplayString() == "OpenAutoMapper.Sql";

    private static (ReturnKind Kind, string? ElementType, ElementModel? Element, bool NullableRequired, bool IsValueTask) ReadReturn(ITypeSymbol returnType, IProviderRules rules, Action<string> shape, List<string> sqlIgnored)
    {
        if (IsSqlSource(returnType))
        {
            var row = SourceRow(((INamedTypeSymbol)returnType).TypeArguments[0], rules, shape, sqlIgnored);
            return row is null ? (ReturnKind.None, null, null, false, false) : (ReturnKind.Source, row.TypeName, row, false, false);
        }

        if (returnType is not INamedTypeSymbol named || named.ContainingNamespace?.ToDisplayString() != "System.Threading.Tasks" || named.Name is not ("Task" or "ValueTask"))
        {
            shape("the return type must be Task, ValueTask, Task/ValueTask<T?>, Task/ValueTask<IReadOnlyList<T>> or Task/ValueTask<scalar>");
            return (ReturnKind.None, null, null, false, false);
        }

        var isValueTask = named.Name == "ValueTask";
        if (named.TypeArguments.Length == 0)
        {
            return (ReturnKind.Execute, null, null, false, isValueTask);
        }

        var argument = named.TypeArguments[0];
        if (argument is INamedTypeSymbol list && list.IsGenericType && list.ConstructedFrom.ToDisplayString() == "System.Collections.Generic.IReadOnlyList<T>")
        {
            var elementSymbol = list.TypeArguments[0];
            var listElement = ReadElement(elementSymbol, rules, shape);
            return (ReturnKind.List, elementSymbol.ToDisplayString(SqlNames.TypeFormat), listElement, false, isValueTask);
        }

        var element = ReadElement(argument, rules, shape);
        if (element is null)
        {
            return (ReturnKind.None, null, null, false, isValueTask);
        }

        if (!element.IsRow)
        {
            // ExecuteScalar yields null for no rows: a reference-type scalar must say so.
            var scalarNullableRequired = argument.IsReferenceType && argument.NullableAnnotation == NullableAnnotation.NotAnnotated;
            return (ReturnKind.Scalar, argument.ToDisplayString(SqlNames.TypeFormat), element, scalarNullableRequired, isValueTask);
        }

        var nullableRequired = argument.NullableAnnotation == NullableAnnotation.NotAnnotated;
        return (ReturnKind.FirstOrDefault, argument.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(SqlNames.TypeFormat), element, nullableRequired, isValueTask);
    }

    /// <summary>
    /// The view model of a SqlSource&lt;T&gt; (ADR 0004 D8): its OData members (<see cref="ODataMembers"/>, the rule the OData
    /// generator applies), each of which a result column must fill; navigations bind to no column. OData never constructs
    /// T (it writes each row as JSON), so its constructors and setters don't matter. A member marked [SqlIgnore] but not
    /// [ODataIgnore] is still an OData member, so it goes into <paramref name="sqlIgnored"/> (OMSQL025).
    /// </summary>
    private static ElementModel? SourceRow(ITypeSymbol type, IProviderRules rules, Action<string> shape, List<string> sqlIgnored)
    {
        if (type is not INamedTypeSymbol { TypeKind: TypeKind.Class } row || Classify(type, rules.UnsignedIntegers).Kind != ClrKind.Unsupported)
        {
            shape("SqlSource<T> takes a class or record T, whose members its result columns fill");
            return null;
        }

        var members = new List<MemberModel>();
        foreach (var property in ODataMembers.PublicProperties(row))
        {
            if (ODataMembers.IsIgnored(property) || ODataMembers.Navigation(property.Type) is not null)
            {
                continue;
            }

            if (ODataMembers.Has(property, SqlNames.SqlIgnoreAttribute))
            {
                sqlIgnored.Add(property.Name);
            }

            var storeType = property.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == SqlNames.SqlStoreTypeAttribute)?.ConstructorArguments.FirstOrDefault().Value as string;
            members.Add(Member(property.Name, property.Type, rules, columnName: ColumnNameOf(property)) with { IsComputed = property.SetMethod is null, StoreType = storeType });
        }

        return new ElementModel(row.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(SqlNames.TypeFormat), true, false, EquatableArray<MemberModel>.From(members), ClrKind.Unsupported, false);
    }

    /// <summary>A scalar or a row type with its bindable members.</summary>
    private static ElementModel? ReadElement(ITypeSymbol type, IProviderRules rules, Action<string> shape)
    {
        var (kind, typeName, nullable, _, _) = Classify(type, rules.UnsignedIntegers);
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
        int? navigations = row.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == SqlNames.SqlResultAttribute)?
            .NamedArguments.FirstOrDefault(a => a.Key == "Navigations").Value.Value is int handling ? handling : null;
        var parameterlessConstructor = row.InstanceConstructors.FirstOrDefault(c => c.Parameters.Length == 0 && c.DeclaredAccessibility == Microsoft.CodeAnalysis.Accessibility.Public);
        if (parameterlessConstructor is not null)
        {
            // [SetsRequiredMembers] on it: the object initializer needn't (and mustn't, it would overwrite them) set required members.
            var setsRequired = parameterlessConstructor.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "System.Diagnostics.CodeAnalysis.SetsRequiredMembersAttribute");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var requiredIgnored = new List<IPropertySymbol>();
            for (var current = row; current is not null && current.SpecialType != SpecialType.System_Object; current = current.BaseType)
            {
                foreach (var property in current.GetMembers().OfType<IPropertySymbol>())
                {
                    if (property.IsStatic || property.IsIndexer || property.SetMethod is null
                        || property.SetMethod.DeclaredAccessibility != Microsoft.CodeAnalysis.Accessibility.Public)
                    {
                        continue;
                    }

                    // [SqlIgnore] is checked before the name is taken, as in 1.3.1: an ignored property that hides a base one
                    // leaves the name to it.
                    if (property.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == SqlNames.SqlIgnoreAttribute))
                    {
                        if (property.IsRequired && !setsRequired)
                        {
                            requiredIgnored.Add(property);
                        }

                        continue;
                    }

                    if (!seen.Add(property.Name))
                    {
                        continue;
                    }

                    members.Add(Member(property.Name, property.Type, rules, columnName: ColumnNameOf(property)) with { IsRequired = property.IsRequired && !setsRequired });
                }
            }

            // A required ignored property still needs a value in the object initializer (default!): as its own member, or,
            // when a base member of that name is bound, through that member should the navigation opt-in leave it unbound
            // (IsRequired is read only for ignored members).
            foreach (var property in requiredIgnored)
            {
                if (seen.Add(property.Name))
                {
                    members.Add(Member(property.Name, property.Type, rules, isIgnored: true) with { IsRequired = true });
                }
                else if (members.FindIndex(m => m.Name == property.Name) is var i and >= 0)
                {
                    members[i] = members[i] with { IsRequired = true };
                }
            }

            return new ElementModel(row.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(SqlNames.TypeFormat), true, false, EquatableArray<MemberModel>.From(members), ClrKind.Unsupported, false, navigations);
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

        var propertiesByName = new Dictionary<string, IPropertySymbol>(StringComparer.OrdinalIgnoreCase);
        for (var current = row; current is not null && current.SpecialType != SpecialType.System_Object; current = current.BaseType)
        {
            foreach (var prop in current.GetMembers().OfType<IPropertySymbol>())
            {
                if (!prop.IsStatic && !prop.IsIndexer && !propertiesByName.ContainsKey(prop.Name))
                {
                    propertiesByName[prop.Name] = prop;
                }
            }
        }

        foreach (var parameter in constructor.Parameters)
        {
            propertiesByName.TryGetValue(parameter.Name, out var matchingProp);
            var ignored = parameter.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == SqlNames.SqlIgnoreAttribute)
                || matchingProp?.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == SqlNames.SqlIgnoreAttribute) == true;
            members.Add(Member(parameter.Name, parameter.Type, rules, ignored, parameter.HasExplicitDefaultValue, ColumnNameOf(parameter, matchingProp)));
        }

        return new ElementModel(row.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(SqlNames.TypeFormat), true, true, EquatableArray<MemberModel>.From(members), ClrKind.Unsupported, false, navigations);
    }

    private static string? ColumnNameOf(ISymbol primary, IPropertySymbol? fallback = null)
    {
        static string? Read(ISymbol? symbol, string attributeName)
        {
            if (symbol is null)
            {
                return null;
            }

            var attr = symbol.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == attributeName);
            return attr?.ConstructorArguments.FirstOrDefault().Value is string name && name.Length > 0 ? name : null;
        }

        return Read(primary, SqlNames.SqlColumnNameAttribute)
            ?? Read(fallback, SqlNames.SqlColumnNameAttribute)
            ?? Read(primary, SqlNames.DataAnnotationsColumnAttribute)
            ?? Read(fallback, SqlNames.DataAnnotationsColumnAttribute);
    }

    private static MemberModel Member(string name, ITypeSymbol type, IProviderRules rules, bool isIgnored = false, bool hasDefaultValue = false, string? columnName = null)
    {
        var (kind, typeName, nullable, known, _) = Classify(type, rules.UnsignedIntegers);
        var elementKind = ClrKind.Unsupported;
        if (kind == ClrKind.Unsupported && rules.CollectionKind(type, result: true) is { } collection)
        {
            (kind, elementKind) = collection;
        }

        var isNavigation = kind == ClrKind.Unsupported && IsNavigationShaped(type, rules);
        return new MemberModel(name, kind, typeName, nullable, known, isIgnored, hasDefaultValue, elementKind, IsNavigation: isNavigation, ColumnName: columnName);
    }

    /// <summary>
    /// A class or interface that isn't a supported scalar, or a collection (an array or an IEnumerable&lt;T&gt;) of one: what
    /// EF Core scaffolds as navigations. Value types, and collections of scalars or of value types, aren't.
    /// </summary>
    private static bool IsNavigationShaped(ITypeSymbol type, IProviderRules rules)
    {
        static bool EntityLike(ITypeSymbol t, IProviderRules rules) =>
            t.TypeKind is TypeKind.Class or TypeKind.Interface && Classify(t, rules.UnsignedIntegers).Kind == ClrKind.Unsupported
            && rules.CollectionKind(t, result: true) is null && !IsEnumerable(t, out _);

        static bool IsEnumerable(ITypeSymbol t, out ITypeSymbol? element)
        {
            var enumerable = (t is INamedTypeSymbol { IsGenericType: true } n && n.ConstructedFrom.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T ? n : null)
                ?? t.AllInterfaces.FirstOrDefault(i => i.ConstructedFrom.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T);
            element = enumerable?.TypeArguments[0];
            return enumerable is not null;
        }

        if (type is IArrayTypeSymbol array)
        {
            return EntityLike(array.ElementType, rules);
        }

        if (type.TypeKind is not (TypeKind.Class or TypeKind.Interface))
        {
            return false;
        }

        return IsEnumerable(type, out var element) ? element is not null && EntityLike(element, rules) : true;
    }

    /// <summary>
    /// A method's navigation-shaped members, left unbound when its result type's handling (its [SqlResult], else the
    /// assembly's [SqlNavigations], <paramref name="assemblyHandling"/>) is Ignore. SqlSource&lt;T&gt; view models follow
    /// the OData rule instead.
    /// </summary>
    public static MethodModel ResolveNavigations(MethodModel method, int assemblyHandling)
    {
        if (method.ReturnKind == ReturnKind.Source || method.Element is not { IsRow: true } element || (element.Navigations ?? assemblyHandling) != 1
            || !element.Members.Any(m => m.IsNavigation && !m.IsIgnored))
        {
            return method;
        }

        var members = element.Members.Select(m => m.IsNavigation && !m.IsIgnored ? m with { IsIgnored = true, IgnoredAsNavigation = true } : m);
        return method with { Element = element with { Members = EquatableArray<MemberModel>.From(members) } };
    }

    /// <summary>Kind, non-nullable type name, nullability, whether nullability is known, enum underlying type.</summary>
    internal static (ClrKind Kind, string TypeName, bool Nullable, bool NullableKnown, string? EnumUnderlying) Classify(ITypeSymbol type, bool unsignedIntegers)
    {
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullableType)
        {
            var inner = Classify(nullableType.TypeArguments[0], unsignedIntegers);
            return (inner.Kind, inner.TypeName, true, true, inner.EnumUnderlying);
        }

        var annotation = type.NullableAnnotation;
        var referenceNullable = annotation != NullableAnnotation.NotAnnotated;
        var referenceKnown = annotation != NullableAnnotation.None;
        var typeName = type.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(SqlNames.TypeFormat);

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
            SpecialType.System_UInt32 when unsignedIntegers => ClrKind.UInt32,
            SpecialType.System_UInt64 when unsignedIntegers => ClrKind.UInt64,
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
