using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace OpenAutoMapper.Sql.Generators;

/// <summary>Everything the emitter needs about one [Sql] method, as equatable data (incremental caching).</summary>
internal sealed record MethodModel(
    string QueryName,
    string HintName,
    EquatableArray<string> TypeDeclarations,
    string? Namespace,
    string Signature,
    string Sql,
    ReturnKind ReturnKind,
    string? ElementType,
    ElementModel? Element,
    bool NullableResultRequired,
    string SessionParameter,
    string CancellationParameter,
    EquatableArray<ParameterModel> Parameters,
    EquatableArray<DiagnosticInfo> ShapeErrors,
    LocationInfo Location,
    bool NullableEnabled,
    bool IsReader,
    bool SqlIsLiteral,
    bool CanStub,
    SessionKind Session,
    bool IsValueTask = false);

internal enum ReturnKind
{
    None,
    Execute,
    FirstOrDefault,
    List,
    Scalar,
    RowCount,

    /// <summary><c>SqlSource&lt;T&gt;</c> (ADR 0004 D3): a description of the query that OData composes around; runs nothing.</summary>
    Source,
}

/// <summary>A result element: a scalar type, or a row type with its bindable members.</summary>
internal sealed record ElementModel(
    string TypeName,
    bool IsRow,
    bool UseConstructor,
    EquatableArray<MemberModel> Members,
    ClrKind ScalarKind,
    bool ScalarNullable,
    int? Navigations = null);

/// <summary>A member of a result row. <see cref="IsComputed"/>: a SqlSource&lt;T&gt; member with no setter (<c>Display => …</c>).</summary>
/// <see cref="IsNavigation"/>: its type is a class or interface that isn't a supported scalar, or a collection of one;
/// <see cref="IgnoredAsNavigation"/>: left unbound for that reason (SqlNavigationHandling.Ignore, OMSQL026).
/// <see cref="IsRequired"/>: a <c>required</c> property, which an object initializer must set.
/// <see cref="StoreType"/>: a SqlSource&lt;T&gt; member's [SqlStoreType], for a column the generator can't type (1.4.0 S6).
internal sealed record MemberModel(string Name, ClrKind Kind, string TypeName, bool IsNullable, bool NullableKnown, bool IsIgnored = false, bool HasDefaultValue = false, ClrKind ElementKind = ClrKind.Unsupported, bool IsComputed = false, bool IsNavigation = false, bool IgnoredAsNavigation = false, bool IsRequired = false, string? StoreType = null, string? ColumnName = null);

/// <summary>A method parameter. <see cref="ElementKind"/> is the element kind of a collection (array) parameter.</summary>
internal sealed record ParameterModel(string Name, ClrKind Kind, string TypeName, bool IsNullable, string? SqlParamStoreType, bool IsTableType, string? EnumUnderlying, ClrKind ElementKind = ClrKind.Unsupported, JsonListModel? Json = null);

/// <summary>
/// A collection parameter without a table type (1.4.0 S5): a list of scalars (<see cref="IsRows"/> false, of
/// <see cref="ScalarKind"/>) or of rows (<see cref="Members"/>, the row type's public readable properties less
/// <c>[SqlIgnore]</c>), sent as one JSON array (SQL Server; PostgreSQL: an array, or jsonb for rows).
/// <see cref="Problem"/> says why it can't be sent, when it can't.
/// </summary>
internal sealed record JsonListModel(string ElementTypeName, ClrKind ScalarKind, bool ScalarNullable, bool IsRows, EquatableArray<MemberModel> Members, string? Problem);

/// <summary>CLR shapes the generator can read and write.</summary>
internal enum ClrKind
{
    Unsupported,
    Boolean,
    Byte,
    Int16,
    Int32,
    Int64,
    Decimal,
    Double,
    Single,
    String,
    DateTime,
    DateOnly,
    DateTimeOffset,
    TimeSpan,
    TimeOnly,
    Guid,
    Bytes,
    Enum,
    TableOfInt32,
    TableOfInt64,
    TableOfGuid,
    TableOfRecords,
    UInt32,
    UInt64,

    /// <summary>A PostgreSQL array: <c>T[]</c> or <c>List&lt;T&gt;</c> (a parameter also <c>IReadOnlyList&lt;T&gt;</c>, <c>IEnumerable&lt;T&gt;</c>); the element kind is kept beside it.</summary>
    Array,
}

internal sealed record DiagnosticInfo(string Id, LocationInfo Location, EquatableArray<string> Arguments)
{
    public static DiagnosticInfo Create(DiagnosticDescriptor descriptor, LocationInfo location, params string[] arguments) =>
        new(descriptor.Id, location, new EquatableArray<string>(arguments.ToImmutableArray()));
}

internal sealed record LocationInfo(string Path, TextSpan Span, LinePositionSpan Lines)
{
    public static readonly LocationInfo None = new("", default, default);

    public static LocationInfo From(Location? location) =>
        location is null || location.SourceTree is null
            ? None
            : new LocationInfo(location.SourceTree.FilePath, location.SourceSpan, location.GetLineSpan().Span);

    public Location ToLocation() => Path.Length == 0 ? Microsoft.CodeAnalysis.Location.None : Microsoft.CodeAnalysis.Location.Create(Path, Span, Lines);
}

internal readonly struct EquatableArray<T> : IEquatable<EquatableArray<T>>, IEnumerable<T>
    where T : IEquatable<T>
{
    public static readonly EquatableArray<T> Empty = new(ImmutableArray<T>.Empty);

    private readonly ImmutableArray<T> _items;

    public EquatableArray(ImmutableArray<T> items)
    {
        _items = items;
    }

    /// <summary>The items; none for <c>default</c>, so a record field left at its default compares and enumerates.</summary>
    public ImmutableArray<T> Items => _items.IsDefault ? ImmutableArray<T>.Empty : _items;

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
            hash = (hash * 31) + (item?.GetHashCode() ?? 0);
        }

        return hash;
    }

    public static EquatableArray<T> From(IEnumerable<T> items) => new(items.ToImmutableArray());
}
