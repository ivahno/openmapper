using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace OpenAutoMapper.OData.Generator;

/// <summary>Everything the emitter needs about one [ODataEntity] type, as equatable data (incremental caching).</summary>
internal sealed record EntityModel(
    string? Namespace,
    string EdmNamespace,
    string Name,
    string TypeName,
    string Declaration,
    EquatableArray<string> Containers,
    string HintName,
    EquatableArray<MemberModel> Members,
    EquatableArray<NavigationModel> Navigations,
    EquatableArray<EnumModel> Enums,
    EquatableArray<int> Key,
    LocationInfo Location);

/// <summary>A C# type and the OData full name it takes in $metadata (OMODATA010: one type per name).</summary>
internal sealed record ODataName(string FullName, string TypeName, LocationInfo Location);

/// <summary>
/// The model of a type, or the errors that stop it from being generated. With errors in its members (not in the type
/// itself), <see cref="Shell"/> declares it still: the generator implements IODataEntity&lt;T&gt; with members that throw,
/// so a navigation to it or MapEntitySet over it compiles and the build shows only the OMODATA error.
/// </summary>
internal sealed record EntityResult(EntityModel? Entity, EquatableArray<DiagnosticInfo> Diagnostics, TypeShell? Shell = null, NameChecks? Names = null);

/// <summary>
/// The naming a type asks for (<see cref="Override"/>: an ODataNamingPolicy value, or null for the assembly's) and the
/// name errors (OMODATA005, OMODATA008) under each policy: the generator picks one once it knows the assembly's.
/// </summary>
internal sealed record NameChecks(int? Override, EquatableArray<DiagnosticInfo> AsDeclared, EquatableArray<DiagnosticInfo> CamelCase);

/// <summary>How a partial view model is declared: what any implementation of IODataEntity&lt;T&gt; on it is written into.</summary>
internal sealed record TypeShell(string? Namespace, string TypeName, string Declaration, EquatableArray<string> Containers, string HintName);

/// <summary>
/// A scalar member. <see cref="Kind"/> is a <c>ValueKind</c> name (for an enum, its underlying integer kind);
/// <see cref="Enum"/> indexes <see cref="EntityModel.Enums"/>, or is -1.
/// </summary>
internal sealed record MemberModel(string ClrName, string Name, string Kind, bool Nullable, int Enum, string CamelName = "");

/// <summary>
/// A navigation. <see cref="ForeignKey"/> is the C# name of the member that holds the key it joins on: on this type for
/// a single-valued navigation (it holds the target's key), on the target for a collection (it holds this type's key).
/// </summary>
internal sealed record NavigationModel(string Name, string TargetTypeName, bool IsCollection, string ForeignKey, string CamelName = "");

/// <summary>An enum type a member uses; <see cref="TypeName"/> is its fully qualified C# name.</summary>
internal sealed record EnumModel(string TypeName, string EdmNamespace, string Name, bool IsFlags, EquatableArray<string> Names, EquatableArray<long> Values);

internal sealed record DiagnosticInfo(string Id, LocationInfo Location, EquatableArray<string> Arguments)
{
    public static DiagnosticInfo Create(DiagnosticDescriptor descriptor, Location? location, params string[] arguments) =>
        new(descriptor.Id, LocationInfo.From(location), EquatableArray<string>.From(arguments));
}

internal sealed record LocationInfo(string Path, TextSpan Span, LinePositionSpan Lines)
{
    public static LocationInfo From(Location? location) =>
        location is null || location.SourceTree is null
            ? new LocationInfo("", default, default)
            : new LocationInfo(location.SourceTree.FilePath, location.SourceSpan, location.GetLineSpan().Span);

    public Location ToLocation() => Path.Length == 0 ? Location.None : Location.Create(Path, Span, Lines);
}

internal readonly struct EquatableArray<T> : IEquatable<EquatableArray<T>>, IEnumerable<T>
    where T : IEquatable<T>
{
    public static readonly EquatableArray<T> Empty = new(ImmutableArray<T>.Empty);

    public EquatableArray(ImmutableArray<T> items)
    {
        Items = items.IsDefault ? ImmutableArray<T>.Empty : items;
    }

    public ImmutableArray<T> Items { get; }

    public int Count => Items.Length;

    public T this[int index] => Items[index];

    public ImmutableArray<T>.Enumerator GetEnumerator() => Items.GetEnumerator();

    IEnumerator<T> IEnumerable<T>.GetEnumerator() => ((IEnumerable<T>)Items).GetEnumerator();

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => ((IEnumerable<T>)Items).GetEnumerator();

    public bool Equals(EquatableArray<T> other) => Items.SequenceEqual(other.Items);

    public override bool Equals(object? obj) => obj is EquatableArray<T> other && Equals(other);

    public override int GetHashCode()
    {
        var hash = 17;
        foreach (var item in Items)
        {
            hash = (hash * 31) + item.GetHashCode();
        }

        return hash;
    }

    public static EquatableArray<T> From(IEnumerable<T> items) => new(items.ToImmutableArray());
}
