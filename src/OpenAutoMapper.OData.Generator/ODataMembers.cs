using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;

namespace OpenAutoMapper.OData.Generator;

/// <summary>
/// Which properties of a view model are OData members (ADR 0004 D8). One rule, in one file: the OData generator builds
/// the member table with it, and both SQL generators (which link this file) check with it that the base query of a
/// <c>SqlSource&lt;T&gt;</c> returns a column for every OData member of <c>T</c>. Attributes are matched by metadata name,
/// so the SQL generators need no reference to OpenAutoMapper.OData.
/// </summary>
internal static class ODataMembers
{
    public const string EntityAttribute = "OpenAutoMapper.OData.ODataEntityAttribute";
    public const string IgnoreAttribute = "OpenAutoMapper.OData.ODataIgnoreAttribute";
    public const string NamingAttribute = "OpenAutoMapper.OData.ODataNamingAttribute";
    private const string JsonIgnoreAttribute = "System.Text.Json.Serialization.JsonIgnoreAttribute";

    private static readonly HashSet<string> _collectionTypes = new(StringComparer.Ordinal)
    {
        "System.Collections.Generic.List<T>",
        "System.Collections.Generic.IReadOnlyList<T>",
        "System.Collections.Generic.IList<T>",
        "System.Collections.Generic.ICollection<T>",
        "System.Collections.Generic.IEnumerable<T>",
    };

    /// <summary>
    /// The candidates: public instance properties with a public getter, own and inherited, base types first, each in
    /// declaration order. An override or a hiding member takes the place of the one it replaces (also when it is ignored).
    /// </summary>
    public static List<IPropertySymbol> PublicProperties(INamedTypeSymbol type)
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

    /// <summary>[ODataIgnore], or [JsonIgnore] unless its Condition is other than Always: not part of the OData contract.</summary>
    public static bool IsIgnored(IPropertySymbol property)
    {
        if (Has(property, IgnoreAttribute))
        {
            return true;
        }

        // [JsonIgnore] ignores always unless its Condition says otherwise (JsonIgnoreCondition.Always is 1).
        var json = property.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == JsonIgnoreAttribute);
        return json is not null && json.NamedArguments.FirstOrDefault(a => a.Key == "Condition").Value.Value is null or 1;
    }

    /// <summary>The target of a navigation: an [ODataEntity] type, or a List, IReadOnlyList, IList, ICollection, IEnumerable or array of one.</summary>
    public static (INamedTypeSymbol Target, bool IsCollection)? Navigation(ITypeSymbol type)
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

    public static bool IsEntity(ITypeSymbol type) => type is INamedTypeSymbol named && Has(named, EntityAttribute);

    public static bool Has(ISymbol symbol, string attribute) => symbol.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == attribute);
}
