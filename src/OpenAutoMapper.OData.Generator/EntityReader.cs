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
    private const string KeyAttribute = "System.ComponentModel.DataAnnotations.KeyAttribute";
    private const string ForeignKeyAttribute = "System.ComponentModel.DataAnnotations.Schema.ForeignKeyAttribute";
    private const string JsonPropertyNameAttribute = "System.Text.Json.Serialization.JsonPropertyNameAttribute";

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

        var properties = ODataMembers.PublicProperties(type);
        var members = new List<MemberModel>();
        var memberSymbols = new List<IPropertySymbol>();
        var navigations = new List<(IPropertySymbol Property, string Name, INamedTypeSymbol Target, bool IsCollection)>();
        var enums = new List<(string TypeName, EnumModel Model)>();
        var keyed = new List<int>();
        foreach (var property in properties)
        {
            var location = property.Locations.FirstOrDefault(l => l.IsInSource) ?? typeLocation;
            if (ODataMembers.IsIgnored(property))
            {
                continue;
            }

            var name = property.GetAttributes().FirstOrDefault(a => Is(a, JsonPropertyNameAttribute))?.ConstructorArguments.FirstOrDefault().Value as string ?? property.Name;
            if (!IsIdentifier(name))
            {
                errors.Add(DiagnosticInfo.Create(ODataDiagnostics.InvalidName, location, display, name));
            }

            var nullable = property.NullableAnnotation != NullableAnnotation.NotAnnotated;
            if (ODataMembers.Navigation(property.Type) is { } navigation)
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
                    enums.Add((enumName, Enum(enumType, enumName)));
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

            members.Add(new MemberModel(property.Name, name, kind, nullable, enumIndex));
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

        // A key can't be null.
        var key = Key(keyed, members.Select(m => m.ClrName));
        if (key.Count == 0 || key.Any(k => members[k].Nullable))
        {
            errors.Add(DiagnosticInfo.Create(ODataDiagnostics.NoKey, typeLocation, display));
        }

        var navigationModels = new List<NavigationModel>();
        if (key.Count > 0 && !key.Any(k => members[k].Nullable))
        {
            var self = new KeyedMembers(memberSymbols.Select(Scalar).ToList(), key);
            foreach (var n in navigations)
            {
                var location = n.Property.Locations.FirstOrDefault(l => l.IsInSource) ?? typeLocation;
                if (ForeignKey(type, self, n.Property, n.Target, n.IsCollection, out var foreignKey) is { } problem)
                {
                    errors.Add(DiagnosticInfo.Create(ODataDiagnostics.NoForeignKey, location, display, n.Property.Name, problem));
                    continue;
                }

                navigationModels.Add(new NavigationModel(n.Name, n.Target.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), n.IsCollection, foreignKey));
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        var ns = type.ContainingNamespace.IsGlobalNamespace ? null : string.Join(".", type.ContainingNamespace.ToDisplayString().Split('.').Select(Escape));
        var containers = new List<string>();
        for (var t = type.ContainingType; t is not null; t = t.ContainingType)
        {
            containers.Insert(0, Declaration(t));
        }

        var typeName = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var hintName = display.Replace("@", "") + ".OData.g.cs";
        if (errors.Count > 0)
        {
            var shell = new TypeShell(ns, typeName, Declaration(type), EquatableArray<string>.From(containers), hintName);
            return new EntityResult(null, EquatableArray<DiagnosticInfo>.From(errors), shell);
        }

        var entity = new EntityModel(
            ns,
            EdmNamespace(type),
            type.Name,
            typeName,
            Declaration(type),
            EquatableArray<string>.From(containers),
            hintName,
            EquatableArray<MemberModel>.From(members),
            EquatableArray<NavigationModel>.From(navigationModels),
            EquatableArray<EnumModel>.From(enums.Select(e => e.Model)),
            EquatableArray<int>.From(key),
            LocationInfo.From(typeLocation));
        return new EntityResult(entity, EquatableArray<DiagnosticInfo>.Empty);
    }

    /// <summary>
    /// The foreign key of a navigation (ADR 0004 D8), or why there is none. A single-valued navigation <c>X</c> joins its
    /// target's key with a member of this type: the one <c>[ForeignKey]</c> names, else <c>XId</c>. A collection joins
    /// this type's key with a member of the target: the one <c>[ForeignKey]</c> names, else this type's name without a
    /// Dto, ViewModel or Model suffix, plus Id (<c>OrderDto.Lines</c>: <c>OrderLineDto.OrderId</c>). The key and the
    /// foreign key are both integers, both strings or both Guids, and the key has one member.
    /// </summary>
    private static string? ForeignKey(INamedTypeSymbol type, KeyedMembers self, IPropertySymbol navigation, INamedTypeSymbol target, bool isCollection, out string foreignKey)
    {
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
        foreach (var property in ODataMembers.PublicProperties(type))
        {
            if (ODataMembers.IsIgnored(property) || ODataMembers.Navigation(property.Type) is not null)
            {
                continue;
            }

            if (Has(property, KeyAttribute))
            {
                keyed.Add(scalars.Count);
            }

            scalars.Add(Scalar(property));
        }

        return new KeyedMembers(scalars, Key(keyed, scalars.Select(m => m.ClrName)));
    }

    /// <summary>The key of a type, as indexes into its scalar members: the <c>[Key]</c> members, else the one named Id.</summary>
    private static List<int> Key(List<int> keyed, IEnumerable<string> clrNames)
    {
        if (keyed.Count > 0)
        {
            return keyed;
        }

        var id = clrNames.ToList().IndexOf("Id");
        return id >= 0 ? new List<int> { id } : new List<int>();
    }

    /// <summary>A member as a key or foreign key: integers of any width match each other, strings and Guids themselves.</summary>
    private static ScalarInfo Scalar(IPropertySymbol property)
    {
        var type = property.Type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullableType ? nullableType.TypeArguments[0] : property.Type;
        var keyKind = type.TypeKind == TypeKind.Enum ? null : Kind(type) switch
        {
            "Byte" or "Int16" or "Int32" or "Int64" => "integer",
            "String" => "string",
            "Guid" => "Guid",
            _ => null,
        };
        return new ScalarInfo(property.Name, keyKind, property.Type.ToDisplayString());
    }

    private sealed record ScalarInfo(string ClrName, string? KeyKind, string TypeName);

    private sealed record KeyedMembers(List<ScalarInfo> Members, List<int> Key);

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

    private static EnumModel Enum(INamedTypeSymbol type, string typeName)
    {
        var fields = type.GetMembers().OfType<IFieldSymbol>().Where(f => f.HasConstantValue).ToList();
        return new EnumModel(
            typeName,
            EdmNamespace(type),
            type.Name,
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

    private static bool Has(ISymbol symbol, string attribute) => ODataMembers.Has(symbol, attribute);

    private static bool Is(AttributeData attribute, string name) => attribute.AttributeClass?.ToDisplayString() == name;
}
