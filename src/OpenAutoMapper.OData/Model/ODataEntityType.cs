using System.Buffers.Text;
using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using OpenAutoMapper.Sql.Composition;

namespace OpenAutoMapper.OData;

/// <summary>An entity type as the OData generator describes it. Created only by generated code.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class ODataEntityType
{
#if NET9_0_OR_GREATER
    private readonly Dictionary<string, ODataMember> _memberExact;
    private readonly Dictionary<string, ODataMember?> _memberInsensitive;
    private readonly Dictionary<string, ODataNavigation>? _navExact;
    private readonly Dictionary<string, ODataNavigation?>? _navInsensitive;
#endif

    public ODataEntityType(string ns, string name, ODataMember[] members, int[] key, ODataNavigation[] navigations)
    {
        Namespace = ns;
        Name = name;
        FullName = ns + "." + name;
        Members = members;
        Key = key;
        KeyMembers = new ODataMember[key.Length];
        for (var i = 0; i < key.Length; i++)
        {
            KeyMembers[i] = members[key[i]];
        }

        Navigations = navigations;
        foreach (var navigation in navigations)
        {
            navigation.Declaring = this;
        }

        HasDateTimeMember = Array.Exists(members, m => m.Kind == ValueKind.DateTime && m.Enum is null);

#if NET9_0_OR_GREATER
        _memberExact = new Dictionary<string, ODataMember>(members.Length, StringComparer.Ordinal);
        _memberInsensitive = new Dictionary<string, ODataMember?>(members.Length, StringComparer.OrdinalIgnoreCase);
        foreach (var m in members)
        {
            _memberExact[m.Name] = m;
            _memberInsensitive[m.Name] = _memberInsensitive.ContainsKey(m.Name) ? null : m;
        }

        if (navigations.Length > 0)
        {
            _navExact = new Dictionary<string, ODataNavigation>(navigations.Length, StringComparer.Ordinal);
            _navInsensitive = new Dictionary<string, ODataNavigation?>(navigations.Length, StringComparer.OrdinalIgnoreCase);
            foreach (var n in navigations)
            {
                _navExact[n.Name] = n;
                _navInsensitive[n.Name] = _navInsensitive.ContainsKey(n.Name) ? null : n;
            }
        }
#endif
    }

    /// <summary>The entity type of a view model: what the OData generator implements as <c>IODataEntity&lt;T&gt;.EntityType</c>.</summary>
    public static ODataEntityType Of<T>()
        where T : IODataEntity<T> => T.EntityType;

    public string Namespace { get; }

    public string Name { get; }

    public string FullName { get; }

    /// <summary>Scalar members in declaration order; <see cref="ODataMember.Index"/> is the position.</summary>
    public ODataMember[] Members { get; }

    /// <summary>Member indexes of the key (also the stable sort tie-breaker for paging).</summary>
    public int[] Key { get; }

    /// <summary>Precomputed key members in declaration order.</summary>
    internal ODataMember[] KeyMembers { get; }

    /// <summary>Whether a scalar member is a DateTime (written in the service's time zone when it has one).</summary>
    internal bool HasDateTimeMember { get; }

    public ODataNavigation[] Navigations { get; }

    /// <summary>ADR 0004 D9: an exact match, else a case-insensitive match when it is unambiguous.</summary>
    public ODataMember? FindMember(ReadOnlySpan<char> name)
    {
#if NET9_0_OR_GREATER
        if (_memberExact.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(name, out var exact))
        {
            return exact;
        }

        return _memberInsensitive.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(name, out var insensitive) ? insensitive : null;
#else
        ODataMember? insensitive = null;
        var insensitiveCount = 0;
        foreach (var item in Members)
        {
            if (name.SequenceEqual(item.Name))
            {
                return item;
            }

            if (name.Equals(item.Name, StringComparison.OrdinalIgnoreCase))
            {
                insensitive = item;
                insensitiveCount++;
            }
        }

        return insensitiveCount == 1 ? insensitive : null;
#endif
    }

    public ODataNavigation? FindNavigation(ReadOnlySpan<char> name)
    {
        if (Navigations.Length == 0)
        {
            return null;
        }

#if NET9_0_OR_GREATER
        if (_navExact!.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(name, out var exact))
        {
            return exact;
        }

        return _navInsensitive!.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(name, out var insensitive) ? insensitive : null;
#else
        ODataNavigation? insensitive = null;
        var insensitiveCount = 0;
        foreach (var item in Navigations)
        {
            if (name.SequenceEqual(item.Name))
            {
                return item;
            }

            if (name.Equals(item.Name, StringComparison.OrdinalIgnoreCase))
            {
                insensitive = item;
                insensitiveCount++;
            }
        }

        return insensitiveCount == 1 ? insensitive : null;
#endif
    }

    /// <summary>The scalar member with a C# name, for keys the generator names; a missing one is a broken model.</summary>
    internal ODataMember ByClrName(string clrName) =>
        Array.Find(Members, m => m.ClrName == clrName) ?? throw new InvalidOperationException($"{FullName} has no scalar member '{clrName}'.");
}

/// <summary>A scalar member of an entity type. Created only by generated code.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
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

    /// <summary>OData and JSON name (ADR 0004 D9: [JsonPropertyName], else the C# name, in lower camel case under ODataNaming).</summary>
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

/// <summary>
/// A navigation member: absent from the payload unless expanded. Its rows come from the entity set mapped for its target
/// type, joined on the target's key and <see cref="ForeignKey"/>. Created only by generated code.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class ODataNavigation
{
    private readonly Func<ODataEntityType> _target;
    private ODataMember? _parentKey;
    private ODataMember? _childKey;

    public ODataNavigation(string name, bool isCollection, string foreignKey, Func<ODataEntityType> target)
    {
        Name = name;
        IsCollection = isCollection;
        ForeignKey = foreignKey;
        _target = target;
        JsonName = JsonEncodedText.Encode(name);
        CountJsonName = JsonEncodedText.Encode(name + "@odata.count");
    }

    public string Name { get; }

    public bool IsCollection { get; }

    /// <summary>
    /// The C# name of the member that holds the key the navigation joins on: on the declaring type for a single-valued
    /// navigation (it holds the target's key), on the target for a collection (it holds the declaring type's key).
    /// </summary>
    public string ForeignKey { get; }

    /// <summary>Lazy, so two entity types can point at each other without a static-initialization cycle.</summary>
    public ODataEntityType Target => _target();

    /// <summary>The type that declares the navigation (set by its <see cref="ODataEntityType"/>).</summary>
    internal ODataEntityType Declaring { get; set; } = null!;

    /// <summary>The member of the declaring type a child row's <see cref="ChildKey"/> equals.</summary>
    internal ODataMember ParentKey => _parentKey ??= IsCollection ? Declaring.Members[Declaring.Key[0]] : Declaring.ByClrName(ForeignKey);

    /// <summary>The member of the target type that identifies the parent a row belongs to.</summary>
    internal ODataMember ChildKey => _childKey ??= IsCollection ? Target.ByClrName(ForeignKey) : Target.Members[Target.Key[0]];

    public JsonEncodedText JsonName { get; }

    public JsonEncodedText CountJsonName { get; }
}

/// <summary>An enum type: member names and their values, in declaration order. Stored as its numbers. Created only by generated code.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class ODataEnumType
{
    private readonly JsonEncodedText[] _jsonNames;
    private readonly byte[][] _utf8Names;
    private readonly bool _isDense;

    public ODataEnumType(string ns, string name, string[] names, long[] values, bool isFlags)
    {
        Namespace = ns;
        Name = name;
        FullName = ns + "." + name;
        Names = names;
        Values = values;
        IsFlags = isFlags;
        _jsonNames = new JsonEncodedText[names.Length];
        _utf8Names = new byte[names.Length][];
        var dense = true;
        for (var i = 0; i < names.Length; i++)
        {
            _jsonNames[i] = JsonEncodedText.Encode(names[i]);
            _utf8Names[i] = Encoding.UTF8.GetBytes(names[i]);
            if (values[i] != i)
            {
                dense = false;
            }
        }

        _isDense = dense;
    }

    public string Namespace { get; }

    public string Name { get; }

    public string FullName { get; }

    public string[] Names { get; }

    public long[] Values { get; }

    /// <summary>Whether the enum is marked [Flags]: a value can then be a combination of members.</summary>
    public bool IsFlags { get; }

    /// <summary>The value of a member name (exact match), or null.</summary>
    internal long? ValueOf(ReadOnlySpan<char> name)
    {
        for (var i = 0; i < Names.Length; i++)
        {
            if (name.SequenceEqual(Names[i]))
            {
                return Values[i];
            }
        }

        return null;
    }

    /// <summary>The name of a value, or null when it isn't a member.</summary>
    internal string? NameOf(long value)
    {
        var i = IndexOfValue(value);
        return i < 0 ? null : Names[i];
    }

    private int IndexOfValue(long value)
    {
        if (_isDense)
        {
            return (ulong)value < (ulong)Values.Length ? (int)value : -1;
        }

        for (var i = 0; i < Values.Length; i++)
        {
            if (Values[i] == value)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>Writes the OData JSON representation of <paramref name="value"/> directly as UTF-8 without heap allocations.</summary>
    internal void WriteJson(Utf8JsonWriter writer, JsonEncodedText propertyName, long value)
    {
        var idx = IndexOfValue(value);
        if (idx >= 0)
        {
            writer.WriteString(propertyName, _jsonNames[idx]);
            return;
        }

        if (IsFlags && value != 0)
        {
            Span<byte> buf = stackalloc byte[128];
            var written = 0;
            var rest = value;
            var overflow = false;
            for (var i = 0; i < Values.Length; i++)
            {
                var bits = Values[i];
                if (bits != 0 && (rest & bits) == bits)
                {
                    var utf8 = _utf8Names[i];
                    var need = (written > 0 ? 1 : 0) + utf8.Length;
                    if (written + need > buf.Length)
                    {
                        overflow = true;
                        break;
                    }

                    if (written > 0)
                    {
                        buf[written++] = (byte)',';
                    }

                    utf8.CopyTo(buf[written..]);
                    written += utf8.Length;
                    rest &= ~bits;
                }
            }

            if (overflow)
            {
                writer.WriteString(propertyName, Format(value));
                return;
            }

            if (rest == 0)
            {
                writer.WriteString(propertyName, buf[..written]);
                return;
            }
        }

        Span<byte> num = stackalloc byte[24];
        Utf8Formatter.TryFormat(value, num, out var len);
        writer.WriteString(propertyName, num[..len]);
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
        var span = text.AsSpan();
        long value = 0;
        var any = false;
        while (true)
        {
            var comma = span.IndexOf(',');
            var item = (comma < 0 ? span : span[..comma]).Trim();
            var v = ValueOf(item);
            if (v is null && long.TryParse(item, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) && IndexOfValue(number) >= 0)
            {
                v = number;
            }

            if (v is null)
            {
                return null;
            }

            value |= v.Value;
            any = true;
            if (comma < 0)
            {
                break;
            }

            span = span[(comma + 1)..];
        }

        return any ? value : null;
    }
}

internal static class EdmTypes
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
