using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace OpenAutoMapper.OData.Generator;

/// <summary>Reads an [ODataEntity] type into an <see cref="EntityModel"/> (ADR 0004 D2, D8, D9), or its errors.</summary>
internal static class EntityReader
{
    public const string EntityAttribute = "OpenAutoMapper.OData.ODataEntityAttribute";
    private const string IgnoreAttribute = "OpenAutoMapper.OData.ODataIgnoreAttribute";
    private const string KeyAttribute = "System.ComponentModel.DataAnnotations.KeyAttribute";
    private const string ForeignKeyAttribute = "System.ComponentModel.DataAnnotations.Schema.ForeignKeyAttribute";
    private const string JsonIgnoreAttribute = "System.Text.Json.Serialization.JsonIgnoreAttribute";
    private const string JsonPropertyNameAttribute = "System.Text.Json.Serialization.JsonPropertyNameAttribute";
    private const string SetsRequiredMembersAttribute = "System.Diagnostics.CodeAnalysis.SetsRequiredMembersAttribute";

    private static readonly HashSet<string> _collectionTypes = new(StringComparer.Ordinal)
    {
        "System.Collections.Generic.List<T>",
        "System.Collections.Generic.IReadOnlyList<T>",
        "System.Collections.Generic.IList<T>",
        "System.Collections.Generic.ICollection<T>",
        "System.Collections.Generic.IEnumerable<T>",
    };

    public static EntityResult Read(GeneratorAttributeSyntaxContext context, CancellationToken cancellationToken)
    {
        var type = (INamedTypeSymbol)context.TargetSymbol;
        var typeLocation = ((TypeDeclarationSyntax)context.TargetNode).Identifier.GetLocation();
        var display = type.ToDisplayString();
        var errors = new List<DiagnosticInfo>();

        if (type.IsStatic || type.IsAbstract)
        {
            errors.Add(DiagnosticInfo.Create(ODataDiagnostics.StaticOrAbstract, typeLocation, display, type.IsStatic ? "static" : "abstract"));
        }

        for (var t = type; t is not null; t = t.ContainingType)
        {
            if (t.IsGenericType)
            {
                errors.Add(DiagnosticInfo.Create(ODataDiagnostics.Generic, typeLocation, display));
                break;
            }
        }

        for (var t = type; t is not null; t = t.ContainingType)
        {
            if (!t.DeclaringSyntaxReferences.Any(r => r.GetSyntax(cancellationToken) is TypeDeclarationSyntax d && d.Modifiers.Any(SyntaxKind.PartialKeyword)))
            {
                errors.Add(DiagnosticInfo.Create(ODataDiagnostics.NotPartial, t.Locations.FirstOrDefault(), t.ToDisplayString()));
            }
        }

        if (errors.Count > 0)
        {
            return new EntityResult(null, EquatableArray<DiagnosticInfo>.From(errors));
        }

        var properties = PublicProperties(type);
        var members = new List<MemberModel>();
        var memberSymbols = new List<IPropertySymbol>();
        var navigations = new List<(IPropertySymbol Property, string Name, INamedTypeSymbol Target, bool IsCollection)>();
        var enums = new List<(string TypeName, EnumModel Model)>();
        var keyed = new List<int>();
        foreach (var property in properties)
        {
            var location = property.Locations.FirstOrDefault(l => l.IsInSource) ?? typeLocation;
            if (Has(property, IgnoreAttribute) || IsJsonIgnored(property))
            {
                continue;
            }

            var name = property.GetAttributes().FirstOrDefault(a => Is(a, JsonPropertyNameAttribute))?.ConstructorArguments.FirstOrDefault().Value as string ?? property.Name;
            if (!IsIdentifier(name))
            {
                errors.Add(DiagnosticInfo.Create(ODataDiagnostics.InvalidName, location, display, name));
            }

            var nullable = property.NullableAnnotation != NullableAnnotation.NotAnnotated;
            if (Navigation(property.Type) is { } navigation)
            {
                navigations.Add((property, name, navigation.Target, navigation.IsCollection));
                continue;
            }

            var valueType = property.Type;
            if (valueType is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullableValue)
            {
                valueType = nullableValue.TypeArguments[0];
                nullable = true;
            }
            else if (valueType.IsValueType)
            {
                nullable = false;
            }

            var enumIndex = -1;
            var kind = Kind(valueType);
            if (valueType is INamedTypeSymbol { TypeKind: TypeKind.Enum, EnumUnderlyingType: { } underlying } enumType && Kind(underlying) is { } underlyingKind and ("Byte" or "Int16" or "Int32" or "Int64"))
            {
                kind = underlyingKind;
                var enumName = enumType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                enumIndex = enums.FindIndex(e => e.TypeName == enumName);
                if (enumIndex < 0)
                {
                    enumIndex = enums.Count;
                    enums.Add((enumName, Enum(enumType, underlyingKind)));
                }
            }

            if (kind is null)
            {
                errors.Add(DiagnosticInfo.Create(ODataDiagnostics.UnsupportedMember, location, display, property.Name, property.Type.ToDisplayString()));
                continue;
            }

            if (Has(property, KeyAttribute))
            {
                keyed.Add(members.Count);
            }

            members.Add(new MemberModel(property.Name, name, kind, valueType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), nullable, enumIndex, InInitializer: false));
            memberSymbols.Add(property);
        }

        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (clrName, name) in members.Select(m => (m.ClrName, m.Name)).Concat(navigations.Select(n => (n.Property.Name, n.Name))))
        {
            if (names.TryGetValue(name, out var other))
            {
                errors.Add(DiagnosticInfo.Create(ODataDiagnostics.DuplicateName, typeLocation, display, other, clrName, name));
            }
            else
            {
                names.Add(name, clrName);
            }
        }

        // [Key] members, else the one named Id; a key can't be null.
        var key = keyed.Count > 0 ? keyed : members.FindIndex(m => m.ClrName == "Id") is var id and >= 0 ? new List<int> { id } : new List<int>();
        if (key.Count == 0 || key.Any(k => members[k].Nullable))
        {
            errors.Add(DiagnosticInfo.Create(ODataDiagnostics.NoKey, typeLocation, display));
        }

        var navigationModels = new List<NavigationModel>();
        if (key.Count > 0 && !key.Any(k => members[k].Nullable))
        {
            var self = new KeyedMembers(memberSymbols.Select((p, i) => Scalar(p, members[i].Name)).ToList(), key);
            foreach (var n in navigations)
            {
                var location = n.Property.Locations.FirstOrDefault(l => l.IsInSource) ?? typeLocation;
                if (ForeignKey(type, self, n.Property, n.Target, n.IsCollection, out var foreignKey, out var constraint) is { } problem)
                {
                    errors.Add(DiagnosticInfo.Create(ODataDiagnostics.NoForeignKey, location, display, n.Property.Name, problem));
                    continue;
                }

                navigationModels.Add(new NavigationModel(
                    n.Property.Name, n.Name, n.Target.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), EdmNamespace(n.Target) + "." + n.Target.Name,
                    n.IsCollection, constraint?.Nullable ?? true, foreignKey, constraint?.Property, constraint?.Referenced));
            }
        }

        var reader = Reader(context.SemanticModel.Compilation, type, properties, memberSymbols, members);
        if (reader is null)
        {
            errors.Add(DiagnosticInfo.Create(ODataDiagnostics.NoConstructor, typeLocation, display));
        }

        if (errors.Count > 0)
        {
            return new EntityResult(null, EquatableArray<DiagnosticInfo>.From(errors));
        }

        cancellationToken.ThrowIfCancellationRequested();
        var ns = type.ContainingNamespace.IsGlobalNamespace ? null : string.Join(".", type.ContainingNamespace.ToDisplayString().Split('.').Select(Escape));
        var containers = new List<string>();
        for (var t = type.ContainingType; t is not null; t = t.ContainingType)
        {
            containers.Insert(0, Declaration(t));
        }

        var entity = new EntityModel(
            ns,
            EdmNamespace(type),
            type.Name,
            type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            Declaration(type),
            EquatableArray<string>.From(containers),
            display.Replace("@", "") + ".OData.g.cs",
            EquatableArray<MemberModel>.From(members),
            EquatableArray<NavigationModel>.From(navigationModels),
            EquatableArray<EnumModel>.From(enums.Select(e => e.Model)),
            EquatableArray<int>.From(key),
            reader!);
        return new EntityResult(entity, EquatableArray<DiagnosticInfo>.Empty);
    }

    /// <summary>
    /// The foreign key of a navigation (ADR 0004 D8), or why there is none. A single-valued navigation <c>X</c> joins its
    /// target's key with a member of this type: the one <c>[ForeignKey]</c> names, else <c>XId</c>. A collection joins
    /// this type's key with a member of the target: the one <c>[ForeignKey]</c> names, else this type's name without a
    /// Dto, ViewModel or Model suffix, plus Id (<c>OrderDto.Lines</c>: <c>OrderLineDto.OrderId</c>). The key and the
    /// foreign key are both integers, both strings or both Guids, and the key has one member.
    /// </summary>
    private static string? ForeignKey(INamedTypeSymbol type, KeyedMembers self, IPropertySymbol navigation, INamedTypeSymbol target, bool isCollection,
        out string foreignKey, out (string Property, string Referenced, bool Nullable)? constraint)
    {
        constraint = null;
        var named = navigation.GetAttributes().FirstOrDefault(a => Is(a, ForeignKeyAttribute))?.ConstructorArguments.FirstOrDefault().Value as string;
        var other = Keyed(target);
        var (holder, holderName, principal, principalName) = isCollection ? (other, target.Name, self, type.Name) : (self, type.Name, other, target.Name);
        foreignKey = named ?? (isCollection ? WithoutSuffix(type.Name) : navigation.Name) + "Id";
        if (principal.Key.Count != 1)
        {
            // No key at all is the principal's own error (OMODATA003); several are this navigation's.
            return principal.Key.Count == 0 ? null : $"'{principalName}' has a composite key, and a navigation joins on a key of one member";
        }

        var fk = foreignKey;
        var member = holder.Members.FirstOrDefault(m => m.ClrName == fk);
        if (member is null)
        {
            return $"'{holderName}' has no OData member '{foreignKey}' to hold the key of '{principalName}'";
        }

        var key = principal.Members[principal.Key[0]];
        if (member.KeyKind is null || member.KeyKind != key.KeyKind)
        {
            return $"'{holderName}.{member.ClrName}' is {member.TypeName} and the key '{principalName}.{key.ClrName}' is {key.TypeName}; both must be integers, both strings or both Guids";
        }

        if (!isCollection)
        {
            constraint = (member.Name, key.Name, member.Nullable);
        }

        return null;
    }

    private static string WithoutSuffix(string name)
    {
        foreach (var suffix in new[] { "ViewModel", "Model", "Dto" })
        {
            if (name.Length > suffix.Length && name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                return name.Substring(0, name.Length - suffix.Length);
            }
        }

        return name;
    }

    /// <summary>The scalar members of a navigation's target and its key, by the rules <see cref="Read"/> applies.</summary>
    private static KeyedMembers Keyed(INamedTypeSymbol type)
    {
        var scalars = new List<ScalarInfo>();
        var keyed = new List<int>();
        foreach (var property in PublicProperties(type))
        {
            if (Has(property, IgnoreAttribute) || IsJsonIgnored(property) || Navigation(property.Type) is not null)
            {
                continue;
            }

            var name = property.GetAttributes().FirstOrDefault(a => Is(a, JsonPropertyNameAttribute))?.ConstructorArguments.FirstOrDefault().Value as string ?? property.Name;
            if (Has(property, KeyAttribute))
            {
                keyed.Add(scalars.Count);
            }

            scalars.Add(Scalar(property, name));
        }

        var key = keyed.Count > 0 ? keyed : scalars.FindIndex(m => m.ClrName == "Id") is var id and >= 0 ? new List<int> { id } : new List<int>();
        return new KeyedMembers(scalars, key);
    }

    /// <summary>A member as a key or foreign key: integers of any width match each other, strings and Guids themselves.</summary>
    private static ScalarInfo Scalar(IPropertySymbol property, string name)
    {
        var type = property.Type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullableType ? nullableType.TypeArguments[0] : property.Type;
        var keyKind = type.TypeKind == TypeKind.Enum ? null : Kind(type) switch
        {
            "Byte" or "Int16" or "Int32" or "Int64" => "integer",
            "String" => "string",
            "Guid" => "Guid",
            _ => null,
        };
        var nullable = !SymbolEqualityComparer.Default.Equals(type, property.Type) || (!type.IsValueType && property.NullableAnnotation != NullableAnnotation.NotAnnotated);
        return new ScalarInfo(property.Name, name, keyKind, property.Type.ToDisplayString(), nullable);
    }

    private sealed record ScalarInfo(string ClrName, string Name, string? KeyKind, string TypeName, bool Nullable);

    private sealed record KeyedMembers(List<ScalarInfo> Members, List<int> Key);

    /// <summary>Public instance properties with a public getter, base types first, each in declaration order.</summary>
    private static List<IPropertySymbol> PublicProperties(INamedTypeSymbol type)
    {
        var chain = new List<INamedTypeSymbol>();
        for (var t = type; t is not null && t.SpecialType != SpecialType.System_Object; t = t.BaseType)
        {
            chain.Insert(0, t);
        }

        var properties = new List<IPropertySymbol>();
        foreach (var property in chain.SelectMany(t => t.GetMembers().OfType<IPropertySymbol>()))
        {
            if (property.IsStatic || property.IsIndexer || property.DeclaredAccessibility != Accessibility.Public || property.GetMethod?.DeclaredAccessibility != Accessibility.Public)
            {
                continue;
            }

            // An override or a hiding member keeps the position of the one it replaces.
            var existing = properties.FindIndex(p => p.Name == property.Name);
            if (existing >= 0)
            {
                properties[existing] = property;
            }
            else
            {
                properties.Add(property);
            }
        }

        return properties;
    }

    /// <summary>
    /// The constructor whose parameters all match a public property by name (case-insensitively) and that, with the
    /// object initializer, lets the reader set the most members; on a tie the parameterless one (unselected members then
    /// keep the type's own defaults), else the one with the most parameters. Members it doesn't take go to the object
    /// initializer when they have a setter or init accessor the type can call. Sets <see cref="MemberModel.InInitializer"/>.
    /// </summary>
    private static ReaderModel? Reader(Compilation compilation, INamedTypeSymbol type, List<IPropertySymbol> properties, List<IPropertySymbol> memberSymbols, List<MemberModel> members)
    {
        var settable = memberSymbols.Select(p => p.SetMethod is { } setter && compilation.IsSymbolAccessibleWithin(setter, type, type)).ToList();
        IMethodSymbol? constructor = null;
        int[] arguments = Array.Empty<int>();
        var assigned = -1;
        foreach (var candidate in type.InstanceConstructors.OrderBy(c => c.Parameters.Length == 0 ? 0 : 1).ThenByDescending(c => c.Parameters.Length))
        {
            var matched = candidate.Parameters.Select(p => p.RefKind == RefKind.None ? Match(properties, p.Name) : null).ToList();
            if (matched.Any(m => m is null) || candidate.Parameters.Any(p => SymbolEqualityComparer.Default.Equals(p.Type, type)))
            {
                continue;
            }

            var candidateArguments = matched.Select(m => memberSymbols.IndexOf(m!)).ToArray();
            var candidateAssigned = Enumerable.Range(0, members.Count).Count(i => settable[i] || candidateArguments.Contains(i));
            if (candidateAssigned > assigned)
            {
                (constructor, arguments, assigned) = (candidate, candidateArguments, candidateAssigned);
            }
        }

        if (constructor is null)
        {
            return null;
        }

        var setsRequired = Has(constructor, SetsRequiredMembersAttribute);
        var required = setsRequired ? new List<string>() : RequiredMembers(type);
        for (var i = 0; i < members.Count; i++)
        {
            var isRequired = required.Contains(members[i].ClrName);
            members[i] = members[i] with { InInitializer = isRequired || (settable[i] && !arguments.Contains(i)) };
        }

        var initialized = new HashSet<string>(members.Where(m => m.InInitializer).Select(m => m.ClrName), StringComparer.Ordinal);
        var useDefaults = constructor.Parameters.Length == 0;
        return new ReaderModel(
            EquatableArray<int>.From(arguments),
            EquatableArray<string>.From(required.Where(r => !initialized.Contains(r))),
            EquatableArray<string>.From(useDefaults ? required : new List<string>()),
            useDefaults);
    }

    private static IPropertySymbol? Match(List<IPropertySymbol> properties, string name) =>
        properties.FirstOrDefault(p => p.Name == name) ?? properties.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Required properties and fields of the type and its bases, which the object initializer must set.</summary>
    private static List<string> RequiredMembers(INamedTypeSymbol type)
    {
        var required = new List<string>();
        for (var t = type; t is not null; t = t.BaseType)
        {
            foreach (var member in t.GetMembers())
            {
                var isRequired = member switch
                {
                    IPropertySymbol p => p.IsRequired,
                    IFieldSymbol f => f.IsRequired,
                    _ => false,
                };
                if (isRequired && !required.Contains(member.Name))
                {
                    required.Add(member.Name);
                }
            }
        }

        return required;
    }

    /// <summary>The target of a navigation: an [ODataEntity] type, or a supported collection of one.</summary>
    private static (INamedTypeSymbol Target, bool IsCollection)? Navigation(ITypeSymbol type)
    {
        if (IsEntity(type))
        {
            return ((INamedTypeSymbol)type, false);
        }

        var element = type switch
        {
            IArrayTypeSymbol { Rank: 1 } array => array.ElementType,
            INamedTypeSymbol { IsGenericType: true, TypeArguments.Length: 1 } generic when _collectionTypes.Contains(generic.ConstructedFrom.ToDisplayString()) => generic.TypeArguments[0],
            _ => null,
        };
        return element is not null && IsEntity(element) ? ((INamedTypeSymbol)element, true) : null;
    }

    private static bool IsEntity(ITypeSymbol type) => type is INamedTypeSymbol named && Has(named, EntityAttribute);

    /// <summary>The ValueKind name of a supported scalar type, or null.</summary>
    private static string? Kind(ITypeSymbol type) => type.SpecialType switch
    {
        SpecialType.System_Boolean => "Boolean",
        SpecialType.System_Byte => "Byte",
        SpecialType.System_Int16 => "Int16",
        SpecialType.System_Int32 => "Int32",
        SpecialType.System_Int64 => "Int64",
        SpecialType.System_Single => "Single",
        SpecialType.System_Double => "Double",
        SpecialType.System_Decimal => "Decimal",
        SpecialType.System_String => "String",
        SpecialType.System_DateTime => "DateTime",
        _ => type.ToDisplayString() switch
        {
            "System.Guid" => "Guid",
            "System.DateTimeOffset" => "DateTimeOffset",
            "System.DateOnly" => "DateOnly",
            "System.TimeOnly" => "TimeOnly",
            _ => null,
        },
    };

    private static EnumModel Enum(INamedTypeSymbol type, string underlyingKind)
    {
        var fields = type.GetMembers().OfType<IFieldSymbol>().Where(f => f.HasConstantValue).ToList();
        return new EnumModel(
            EdmNamespace(type),
            type.Name,
            "Edm." + underlyingKind,
            type.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "System.FlagsAttribute"),
            EquatableArray<string>.From(fields.Select(f => f.Name)),
            EquatableArray<long>.From(fields.Select(f => Convert.ToInt64(f.ConstantValue, CultureInfo.InvariantCulture))));
    }

    /// <summary>The CSDL namespace: the C# namespace, or "Default" for the global namespace (CSDL needs one).</summary>
    private static string EdmNamespace(INamedTypeSymbol type) =>
        type.ContainingNamespace.IsGlobalNamespace ? "Default" : type.ContainingNamespace.ToDisplayString();

    private static string Declaration(INamedTypeSymbol type)
    {
        var keyword = type.IsRecord
            ? (type.TypeKind == TypeKind.Struct ? "record struct" : "record")
            : type.TypeKind switch
            {
                TypeKind.Struct => "struct",
                TypeKind.Interface => "interface",
                _ => "class",
            };
        return "partial " + keyword + " " + Escape(type.Name);
    }

    /// <summary>A name as C# code writes it: a keyword gets '@'.</summary>
    public static string Escape(string name) => SyntaxFacts.GetKeywordKind(name) == SyntaxKind.None ? name : "@" + name;

    private static bool IsJsonIgnored(IPropertySymbol property)
    {
        // [JsonIgnore] ignores always unless its Condition says otherwise (JsonIgnoreCondition.Always is 1).
        var attribute = property.GetAttributes().FirstOrDefault(a => Is(a, JsonIgnoreAttribute));
        return attribute is not null && attribute.NamedArguments.FirstOrDefault(a => a.Key == "Condition").Value.Value is null or 1;
    }

    /// <summary>OData's SimpleIdentifier (CSDL 4.01 §15.2): a letter or '_', then letters, digits or '_'; at most 128.</summary>
    private static bool IsIdentifier(string name)
    {
        if (name.Length is 0 or > 128)
        {
            return false;
        }

        for (var i = 0; i < name.Length; i++)
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(name[i]);
            var letter = category is UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or UnicodeCategory.TitlecaseLetter
                or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter or UnicodeCategory.LetterNumber || name[i] == '_';
            var other = category is UnicodeCategory.DecimalDigitNumber or UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark
                or UnicodeCategory.ConnectorPunctuation or UnicodeCategory.Format;
            if (!letter && (i == 0 || !other))
            {
                return false;
            }
        }

        return true;
    }

    private static bool Has(ISymbol symbol, string attribute) => symbol.GetAttributes().Any(a => Is(a, attribute));

    private static bool Is(AttributeData attribute, string name) => attribute.AttributeClass?.ToDisplayString() == name;
}
