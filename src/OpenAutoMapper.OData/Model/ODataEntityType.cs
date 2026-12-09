using System.Globalization;
using System.Text.Json;
using OpenAutoMapper.Sql.Composition;

namespace OpenAutoMapper.OData;

/// <summary>An entity type as the OData generator describes it. Created only by generated code.</summary>
public sealed class ODataEntityType
{
    public ODataEntityType(string ns, string name, ODataMember[] members, int[] key, ODataNavigation[] navigations, ODataEnumType[] enums, string csdl)
    {
        Namespace = ns;
        Name = name;
        Members = members;
        Key = key;
        Navigations = navigations;
        Enums = enums;
        Csdl = csdl;
    }

    public string Namespace { get; }

    public string Name { get; }

    public string FullName => Namespace + "." + Name;

    /// <summary>Scalar members in declaration order; <see cref="ODataMember.Index"/> is the position.</summary>
    public ODataMember[] Members { get; }

    /// <summary>Member indexes of the key (also the stable sort tie-breaker for paging).</summary>
    public int[] Key { get; }

    public ODataNavigation[] Navigations { get; }

    /// <summary>Enum types the members use; their CSDL is written once per service.</summary>
    public ODataEnumType[] Enums { get; }

    /// <summary>The &lt;EntityType&gt; element.</summary>
    public string Csdl { get; }

    /// <summary>ADR 0004 D9: an exact match, else a case-insensitive match when it is unambiguous.</summary>
    public ODataMember? FindMember(ReadOnlySpan<char> name) => Find(Members, name, static m => m.Name);

    public ODataNavigation? FindNavigation(ReadOnlySpan<char> name) => Find(Navigations, name, static n => n.Name);

    private static TItem? Find<TItem>(TItem[] items, ReadOnlySpan<char> name, Func<TItem, string> nameOf)
        where TItem : class
    {
        TItem? insensitive = null;
        var insensitiveCount = 0;
        foreach (var item in items)
        {
            var n = nameOf(item);
            if (name.SequenceEqual(n))
            {
                return item;
            }

            if (name.Equals(n, StringComparison.OrdinalIgnoreCase))
            {
                insensitive = item;
                insensitiveCount++;
            }
        }

        return insensitiveCount == 1 ? insensitive : null;
    }
}

/// <summary>A scalar member of an entity type.</summary>
public sealed class ODataMember
{
    public ODataMember(int index, string name, string clrName, ValueKind kind, bool nullable, ODataEnumType? enumType = null)
    {
        Index = index;
        Name = name;
        ClrName = clrName;
        Kind = kind;
        Nullable = nullable;
        Enum = enumType;
        JsonName = JsonEncodedText.Encode(name);
    }

    public int Index { get; }

    /// <summary>OData and JSON name (ADR 0004 D9: [JsonPropertyName] or the C# name).</summary>
    public string Name { get; }

    /// <summary>The C# member name: what a base query's column is bound to (<see cref="SqlColumn.Member"/>).</summary>
    public string ClrName { get; }

    public JsonEncodedText JsonName { get; }

    /// <summary>The C# value kind; for an enum, its underlying integer kind with <see cref="Enum"/> set.</summary>
    public ValueKind Kind { get; }

    /// <summary>Whether the C# member can hold null.</summary>
    public bool Nullable { get; }

    public ODataEnumType? Enum { get; }

    public string EdmType => Enum is { } e ? e.FullName : EdmTypes.Of(Kind);
}

/// <summary>A navigation member: absent from the payload unless expanded; filled from a child source.</summary>
public sealed class ODataNavigation
{
    private readonly Func<ODataEntityType> _target;

    public ODataNavigation(string name, string clrName, bool isCollection, Func<ODataEntityType> target)
    {
        Name = name;
        ClrName = clrName;
        IsCollection = isCollection;
        _target = target;
        JsonName = JsonEncodedText.Encode(name);
        CountJsonName = JsonEncodedText.Encode(name + "@odata.count");
    }

    public string Name { get; }

    /// <summary>The C# member name, matched against the developer's <c>o => o.Lines</c>.</summary>
    public string ClrName { get; }

    public bool IsCollection { get; }

    /// <summary>Lazy, so two entity types can point at each other without a static-initialization cycle.</summary>
    public ODataEntityType Target => _target();

    public JsonEncodedText JsonName { get; }

    public JsonEncodedText CountJsonName { get; }
}

/// <summary>An enum type: member names and their values, in declaration order. Stored as its numbers.</summary>
public sealed class ODataEnumType
{
    public ODataEnumType(string ns, string name, string[] names, long[] values, bool isFlags, string csdl)
    {
        Name = name;
        FullName = ns + "." + name;
        Names = names;
        Values = values;
        IsFlags = isFlags;
        Csdl = csdl;
    }

    public string Name { get; }

    public string FullName { get; }

    public string[] Names { get; }

    public long[] Values { get; }

    /// <summary>Whether the enum is marked [Flags]: a value can then be a combination of members.</summary>
    public bool IsFlags { get; }

    public string Csdl { get; }

    /// <summary>The value of a member name (exact match), or null.</summary>
    public long? ValueOf(string name)
    {
        var i = Array.IndexOf(Names, name);
        return i < 0 ? null : Values[i];
    }

    /// <summary>The name of a value, or null when it isn't a member.</summary>
    public string? NameOf(long value)
    {
        var i = Array.IndexOf(Values, value);
        return i < 0 ? null : Names[i];
    }

    /// <summary>
    /// How OData JSON writes a value: a member's name; for a [Flags] enum, a combination of members joined by commas;
    /// else the number, as text.
    /// </summary>
    internal string Format(long value)
    {
        if (NameOf(value) is { } member)
        {
            return member;
        }

        if (IsFlags && value != 0)
        {
            var names = new List<string>();
            var rest = value;
            for (var i = 0; i < Values.Length; i++)
            {
                var bits = Values[i];
                if (bits != 0 && (rest & bits) == bits)
                {
                    names.Add(Names[i]);
                    rest &= ~bits;
                }
            }

            if (rest == 0)
            {
                return string.Join(",", names);
            }
        }

        return value.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The value of an enum literal's text: a member name, a member's value as a number ('2'), or several of either
    /// joined by commas and or-ed together (flags); null when a part is neither.
    /// </summary>
    internal long? Parse(string text)
    {
        long value = 0;
        var any = false;
        foreach (var part in text.Split(','))
        {
            var item = part.Trim();
            var v = ValueOf(item);
            if (v is null && long.TryParse(item, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) && NameOf(number) is not null)
            {
                v = number;
            }

            if (v is null)
            {
                return null;
            }

            value |= v.Value;
            any = true;
        }

        return any ? value : null;
    }
}

public static class EdmTypes
{
    public static string Of(ValueKind kind) => kind switch
    {
        ValueKind.Boolean => "Edm.Boolean",
        ValueKind.Byte => "Edm.Byte",
        ValueKind.Int16 => "Edm.Int16",
        ValueKind.Int32 => "Edm.Int32",
        ValueKind.Int64 => "Edm.Int64",
        ValueKind.Single => "Edm.Single",
        ValueKind.Double => "Edm.Double",
        ValueKind.Decimal => "Edm.Decimal",
        ValueKind.String => "Edm.String",
        ValueKind.Guid => "Edm.Guid",
        ValueKind.DateOnly => "Edm.Date",
        ValueKind.TimeOnly => "Edm.TimeOfDay",
        _ => "Edm.DateTimeOffset", // DateTimeOffset, and DateTime (as Microsoft.OData does)
    };
}
