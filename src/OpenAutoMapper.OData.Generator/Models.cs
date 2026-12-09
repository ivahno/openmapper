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
    ReaderModel Reader);

/// <summary>The model of a type, or the errors that stop it from being generated.</summary>
internal sealed record EntityResult(EntityModel? Entity, EquatableArray<DiagnosticInfo> Diagnostics);

/// <summary>
/// A scalar member. <see cref="Kind"/> is a <c>ValueKind</c> name (for an enum, its underlying integer kind);
/// <see cref="Enum"/> indexes <see cref="EntityModel.Enums"/>, or is -1.
/// </summary>
internal sealed record MemberModel(string ClrName, string Name, string Kind, string TypeName, bool Nullable, int Enum, bool InInitializer);

/// <summary>
/// A navigation. <see cref="ForeignKey"/> is the C# name of the member that holds the key it joins on: on this type for
/// a single-valued navigation (it holds the target's key), on the target for a collection (it holds this type's key).
/// For a single-valued navigation, <see cref="Property"/> and <see cref="ReferencedProperty"/> are the OData names of
/// the CSDL referential constraint: the foreign key here and the target's key; it is nullable when its foreign key is
/// (CSDL ties the principal's multiplicity to the dependent properties' nullability).
/// </summary>
internal sealed record NavigationModel(string ClrName, string Name, string TargetTypeName, string TargetEdmName, bool IsCollection, bool Nullable, string ForeignKey, string? Property, string? ReferencedProperty);

internal sealed record EnumModel(string EdmNamespace, string Name, string UnderlyingEdmType, bool IsFlags, EquatableArray<string> Names, EquatableArray<long> Values);

/// <summary>
/// How <c>Read</c> builds the view model: the constructor's arguments (a member index, or -1 for <c>default!</c>), the
/// required members that aren't scalar members (set to <c>default!</c>), and whether a defaults instance is kept for
/// members at ordinal -1 (only when the constructor takes no parameters).
/// </summary>
internal sealed record ReaderModel(EquatableArray<int> Arguments, EquatableArray<string> RequiredOthers, EquatableArray<string> RequiredForDefaults, bool UseDefaults);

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
