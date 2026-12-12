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

        // The naming the type asks for (null: the assembly's); the names under both are checked below.
        int? naming = context.Attributes.FirstOrDefault()?.NamedArguments.FirstOrDefault(a => a.Key == "Naming").Value.Value is int asked ? asked : null;
        var declaredErrors = new List<DiagnosticInfo>();
        var camelErrors = new List<DiagnosticInfo>();
        var properties = ODataMembers.PublicProperties(type);
        var members = new List<MemberModel>();
        var memberSymbols = new List<IPropertySymbol>();
        var navigations = new List<(IPropertySymbol Property, string Name, string CamelName, INamedTypeSymbol Target, bool IsCollection)>();
        var enums = new List<(string TypeName, EnumModel Model)>();
        var keyed = new List<int>();
        foreach (var property in properties)
        {
            var location = property.Locations.FirstOrDefault(l => l.IsInSource) ?? typeLocation;
            if (ODataMembers.IsIgnored(property))
            {
                continue;
            }

            var explicitName = property.GetAttributes().FirstOrDefault(a => Is(a, JsonPropertyNameAttribute))?.ConstructorArguments.FirstOrDefault().Value as string;
            var name = explicitName ?? property.Name;
            var camelName = explicitName ?? CamelCase(property.Name);
            if (!IsIdentifier(name))
            {
                declaredErrors.Add(DiagnosticInfo.Create(ODataDiagnostics.InvalidName, location, display, name));
            }

            if (!IsIdentifier(camelName))
            {
                camelErrors.Add(DiagnosticInfo.Create(ODataDiagnostics.InvalidName, location, display, camelName));
            }

            var nullable = property.NullableAnnotation != NullableAnnotation.NotAnnotated;
            if (ODataMembers.Navigation(property.Type) is { } navigation)
            {
                navigations.Add((property, name, camelName, navigation.Target, navigation.IsCollection));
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

            members.Add(new MemberModel(property.Name, name, kind, nullable, enumIndex, camelName));
            memberSymbols.Add(property);
        }

        Duplicates(members.Select(m => (m.ClrName, m.Name)).Concat(navigations.Select(n => (n.Property.Name, n.Name))), declaredErrors);
        Duplicates(members.Select(m => (m.ClrName, m.CamelName)).Concat(navigations.Select(n => (n.Property.Name, n.CamelName))), camelErrors);

        void Duplicates(IEnumerable<(string ClrName, string Name)> all, List<DiagnosticInfo> into)
        {
            var names = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (clrName, name) in all)
            {
                if (names.TryGetValue(name, out var other))
                {
                    into.Add(DiagnosticInfo.Create(ODataDiagnostics.DuplicateName, typeLocation, display, other, clrName, name));
                }
                else
                {
                    names.Add(name, clrName);
                }
            }
        }

        var nameChecks = new NameChecks(naming, EquatableArray<DiagnosticInfo>.From(declaredErrors), EquatableArray<DiagnosticInfo>.From(camelErrors));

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

                navigationModels.Add(new NavigationModel(n.Name, n.Target.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), n.IsCollection, foreignKey, n.CamelName));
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
        var shell = new TypeShell(ns, typeName, Declaration(type), EquatableArray<string>.From(containers), hintName);
        if (errors.Count > 0)
        {
            return new EntityResult(null, EquatableArray<DiagnosticInfo>.From(errors), shell, nameChecks);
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
        return new EntityResult(entity, EquatableArray<DiagnosticInfo>.Empty, shell, nameChecks);
    }

    /// <summary>
    /// The result under the naming that applies (the type's, else the assembly's <paramref name="assemblyPolicy"/>): its
    /// name errors join the others, and with camel case the members and navigations take their camel-case names. With a
    /// name error the type gets its shell (members that throw), as with any member error.
    /// </summary>
    public static EntityResult Resolve(EntityResult result, int assemblyPolicy)
    {
        if (result.Names is not { } names)
        {
            return result;
        }

        var camel = (names.Override ?? assemblyPolicy) == 1;
        var nameErrors = camel ? names.CamelCase : names.AsDeclared;
        var diagnostics = EquatableArray<DiagnosticInfo>.From(result.Diagnostics.Concat(nameErrors));
        if (result.Entity is not { } entity || nameErrors.Count > 0)
        {
            return new EntityResult(null, diagnostics, result.Shell);
        }

        if (camel)
        {
            entity = entity with
            {
                Members = EquatableArray<MemberModel>.From(entity.Members.Select(m => m with { Name = m.CamelName })),
                Navigations = EquatableArray<NavigationModel>.From(entity.Navigations.Select(n => n with { Name = n.CamelName })),
            };
        }

        return new EntityResult(entity, diagnostics);
    }

    /// <summary>
    /// Lower camel case, exactly as Microsoft.OData.ModelBuilder's <c>LowerCamelCaser</c> (<c>EnableLowerCamelCase()</c>)
    /// converts a name, so a service replacing one built with it keeps its names (no package dependency): unless the first
    /// character is upper case, the name is unchanged; otherwise characters are lowered up to the last upper-case letter
    /// that a lower-case one follows (<c>HTTPStatus</c> is <c>httpStatus</c>, <c>ID</c> is <c>id</c>, <c>MyURL</c> is
    /// <c>myurl</c>). System.Text.Json's <c>JsonNamingPolicy.CamelCase</c> agrees except that it stops after a second
    /// character that isn't upper case, which differs when two upper-case ones follow it or one that ends the name
    /// (<c>myURL</c>, <c>b2BOrder</c>, <c>a_B</c>). The tests compare it with both.
    /// </summary>
    internal static string CamelCase(string name)
    {
        if (string.IsNullOrEmpty(name) || !char.IsUpper(name[0]))
        {
            return name;
        }

        var chars = name.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            // Stop before the character a lower-case one follows: it starts the next word.
            if (i > 0 && i + 1 < chars.Length && !char.IsUpper(chars[i + 1]))
            {
                break;
            }

            chars[i] = char.ToLowerInvariant(chars[i]);
        }

        return new string(chars);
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
