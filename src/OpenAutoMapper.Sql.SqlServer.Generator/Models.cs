using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace OpenAutoMapper.Sql.SqlServer.Generator;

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
    bool CanStub);

internal enum ReturnKind
{
    None,
    Execute,
    FirstOrDefault,
    List,
    Scalar,
    RowCount,
}

/// <summary>A result element: a scalar type, or a row type with its bindable members.</summary>
internal sealed record ElementModel(
    string TypeName,
    bool IsRow,
    bool UseConstructor,
    EquatableArray<MemberModel> Members,
    ClrKind ScalarKind,
    bool ScalarNullable);

internal sealed record MemberModel(string Name, ClrKind Kind, string TypeName, bool IsNullable, bool NullableKnown, bool IsIgnored = false, bool HasDefaultValue = false);

internal sealed record ParameterModel(string Name, ClrKind Kind, string TypeName, bool IsNullable, string? SqlParamStoreType, bool IsTableType, string? EnumUnderlying);

internal sealed record ColumnModel(string Schema, string Table, string Column, string StoreType, bool IsNullable);

internal sealed record MetadataModel(string DefaultSchema, EquatableArray<ColumnModel> Columns)
{
    public static readonly MetadataModel Empty = new("dbo", EquatableArray<ColumnModel>.Empty);

    private Dictionary<(string Schema, string Table), Dictionary<string, ColumnModel>>? _index;

    public bool TableExists(string schema, string table) =>
        GetIndex().ContainsKey((schema, table));

    public bool TryGetColumn(string? schema, string? table, string columnName, out ColumnModel? column)
    {
        if (schema is not null && table is not null
            && GetIndex().TryGetValue((schema, table), out var columns)
            && columns.TryGetValue(columnName, out column))
        {
            return true;
        }

        column = null;
        return false;
    }

    public bool Equals(MetadataModel? other) =>
        other is not null && string.Equals(DefaultSchema, other.DefaultSchema, StringComparison.Ordinal) && Columns.Equals(other.Columns);

    public override int GetHashCode() => (DefaultSchema.GetHashCode() * 397) ^ Columns.GetHashCode();

    private Dictionary<(string Schema, string Table), Dictionary<string, ColumnModel>> GetIndex()
    {
        var existing = System.Threading.Volatile.Read(ref _index);
        if (existing is not null)
        {
            return existing;
        }

        var built = new Dictionary<(string Schema, string Table), Dictionary<string, ColumnModel>>(TableKeyComparer.Instance);
        foreach (var c in Columns.Items)
        {
            var key = (c.Schema, c.Table);
            if (!built.TryGetValue(key, out var tableColumns))
            {
                tableColumns = new Dictionary<string, ColumnModel>(StringComparer.OrdinalIgnoreCase);
                built[key] = tableColumns;
            }

            if (!tableColumns.ContainsKey(c.Column))
            {
                tableColumns[c.Column] = c;
            }
        }

        return System.Threading.Interlocked.CompareExchange(ref _index, built, null) ?? built;
    }

    private sealed class TableKeyComparer : IEqualityComparer<(string Schema, string Table)>
    {
        public static readonly TableKeyComparer Instance = new();

        public bool Equals((string Schema, string Table) x, (string Schema, string Table) y) =>
            string.Equals(x.Schema, y.Schema, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.Table, y.Table, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Schema, string Table) obj) =>
            (StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Schema) * 397)
            ^ StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Table);
    }
}

internal sealed record BoundSqlIndex(EquatableArray<BoundSql> Items)
{
    private Dictionary<string, BoundSql>? _bySql;

    public BoundSql Find(string sql)
    {
        var map = GetMap();
        return map.TryGetValue(sql, out var bound) ? bound : BoundSql.Failed(sql, "no bind result");
    }

    public bool Equals(BoundSqlIndex? other) => other is not null && Items.Equals(other.Items);

    public override int GetHashCode() => Items.GetHashCode();

    private Dictionary<string, BoundSql> GetMap()
    {
        var existing = System.Threading.Volatile.Read(ref _bySql);
        if (existing is not null)
        {
            return existing;
        }

        var built = new Dictionary<string, BoundSql>(Items.Count, StringComparer.Ordinal);
        foreach (var item in Items.Items)
        {
            if (!built.ContainsKey(item.Sql))
            {
                built[item.Sql] = item;
            }
        }

        return System.Threading.Interlocked.CompareExchange(ref _bySql, built, null) ?? built;
    }
}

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
            hash = (hash * 31) + (item?.GetHashCode() ?? 0);
        }

        return hash;
    }

    public static EquatableArray<T> From(IEnumerable<T> items) => new(items.ToImmutableArray());
}
