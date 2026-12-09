using System.Buffers;
using System.Data.Common;
using System.Text.Json;
using OpenAutoMapper.OData.Language;
using OpenAutoMapper.Sql;
using OpenAutoMapper.Sql.Composition;

namespace OpenAutoMapper.OData.Composition;

/// <summary>
/// The rows a navigation reads in one request: the base query of the entity set mapped for its target type, and how
/// to buffer them (typed by the target view model).
/// </summary>
internal sealed class NavigationSource
{
    private readonly Func<ExpandNode, ChildLayout, ChildBuffer[], ChildBuffer> _collection;
    private readonly Func<ExpandNode, ChildLayout, ChildBuffer[], ChildBuffer> _single;

    private NavigationSource(SqlSource source, Func<ExpandNode, ChildLayout, ChildBuffer[], ChildBuffer> collection, Func<ExpandNode, ChildLayout, ChildBuffer[], ChildBuffer> single)
    {
        Source = source;
        _collection = collection;
        _single = single;
    }

    public SqlSource Source { get; }

    public static NavigationSource Of<T>(SqlSource<T> source)
        where T : IODataEntity<T> =>
        new(source, static (node, layout, nested) => new CollectionBuffer<T>(node, layout, nested), static (node, layout, nested) => new SingleBuffer<T>(node, layout, nested));

    /// <summary>A buffer for the children of one page.</summary>
    public ChildBuffer CreateBuffer(ExpandNode node, ChildLayout layout, ChildBuffer[] nested) =>
        (node.IsCollection ? _collection : _single)(node, layout, nested);
}

/// <summary>
/// The navigation sources of one request, each built on first use and then reused (so a type read twice binds the same
/// parameters; the root's type reads the root source): <c>resolve</c> gives the source of the entity set mapped for a
/// target type, from the request's session and user. Without it (a query run without an OData service) a navigation
/// can't be read.
/// </summary>
internal sealed class NavigationSources
{
    private readonly Func<ODataEntityType, NavigationSource>? _resolve;
    private readonly Dictionary<string, NavigationSource> _byType = new(StringComparer.Ordinal);

    public NavigationSources(Func<ODataEntityType, NavigationSource>? resolve, ODataEntityType rootType, Func<NavigationSource> root)
    {
        _resolve = resolve;
        if (resolve is not null)
        {
            _byType[rootType.FullName] = root();
        }
    }

    public NavigationSource For(ODataNavigation navigation)
    {
        var target = navigation.Target;
        if (_byType.TryGetValue(target.FullName, out var source))
        {
            return source;
        }

        if (_resolve is null)
        {
            throw ODataException.NotSupported($"Navigation '{navigation.Name}' without an OData service (it reads the entity set mapped for {target.Name})", "$filter");
        }

        return _byType[target.FullName] = _resolve(target);
    }
}

/// <summary>One <c>$expand</c> item bound to its navigation's source, with its own nested items.</summary>
internal sealed class ExpandNode
{
    public ExpandNode(ExpandSpec spec, NavigationSource source, ExpandNode? parent, int id)
    {
        Spec = spec;
        Source = source;
        Parent = parent;
        Alias = "c" + id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        PageAlias = Alias + "p";
    }

    public ExpandSpec Spec { get; }

    public NavigationSource Source { get; }

    /// <summary>The navigation's base query.</summary>
    public SqlSource Child => Source.Source;

    public ODataNavigation Navigation => Spec.Navigation;

    public ExpandNode? Parent { get; }

    public ExpandNode[] Children { get; set; } = [];

    public bool IsCollection => Spec.Navigation.IsCollection;

    /// <summary>The child base inside its statement.</summary>
    public string Alias { get; }

    /// <summary>The numbered (paged) child rows of a collection.</summary>
    public string PageAlias { get; }

    /// <summary>Lower bound (exclusive) and upper bound (inclusive) of the nested page, as parameters.</summary>
    public SqlParam? SkipParam { get; set; }

    public SqlParam? UpToParam { get; set; }
}

/// <summary>Where the columns of the page are: per member index, the reader ordinal or -1, and each root expansion's parent key.</summary>
internal sealed class RowLayout(int[] ordinals, int[] parentKeyOrdinals, (ODataMember Member, int Ordinal)[] applyColumns)
{
    public int[] Ordinals { get; } = ordinals;

    /// <summary>Aligned with the root expansion nodes.</summary>
    public int[] ParentKeyOrdinals { get; } = parentKeyOrdinals;

    /// <summary>For $apply output: each selected member and its ordinal.</summary>
    public (ODataMember Member, int Ordinal)[] ApplyColumns { get; } = applyColumns;
}

internal sealed class ChildLayout(int[] ordinals, int keyOrdinal, int rowNumberOrdinal, int countOrdinal, int[] nestedKeyOrdinals)
{
    public int[] Ordinals { get; } = ordinals;

    /// <summary>The child key: which parent the row belongs to.</summary>
    public int KeyOrdinal { get; } = keyOrdinal;

    /// <summary>ROW_NUMBER() per parent (collections): rows outside the nested page only carry the count.</summary>
    public int RowNumberOrdinal { get; } = rowNumberOrdinal;

    public int CountOrdinal { get; } = countOrdinal;

    /// <summary>Aligned with the node's nested expansions: this row's parent key for each.</summary>
    public int[] NestedKeyOrdinals { get; } = nestedKeyOrdinals;
}

/// <summary>
/// A key value normalized across integer widths, so a parent's int and a child's bigint match. The OData generator lets
/// only integers, strings and Guids be keys of navigations (OMODATA009).
/// </summary>
internal readonly record struct RowKey(long Number, string? Text, Guid Uuid)
{
    /// <summary>Reads the key at <paramref name="ordinal"/> by the member's kind; false when it is null.</summary>
    public static bool TryRead(DbDataReader reader, int ordinal, ValueKind kind, out RowKey key)
    {
        if (reader.IsDBNull(ordinal))
        {
            key = default;
            return false;
        }

        key = kind switch
        {
            ValueKind.Byte => new RowKey(reader.GetByte(ordinal), null, default),
            ValueKind.Int16 => new RowKey(reader.GetInt16(ordinal), null, default),
            ValueKind.Int32 => new RowKey(reader.GetInt32(ordinal), null, default),
            ValueKind.Int64 => new RowKey(reader.GetInt64(ordinal), null, default),
            ValueKind.String => new RowKey(0, reader.GetString(ordinal), default),
            ValueKind.Guid => new RowKey(0, null, reader.GetGuid(ordinal)),
            _ => throw new InvalidOperationException($"A {kind} key is not supported for $expand."),
        };
        return true;
    }
}

/// <summary>
/// What one response may buffer (<see cref="ODataLimits.MaxResponseRows"/>, <see cref="ODataLimits.MaxResponseBytes"/>):
/// rows read for the page and every expansion, and the JSON written for them, checked as each row is read.
/// </summary>
internal sealed class ResponseBudget(ODataLimits limits)
{
    private long _rows;
    private long _childBytes;

    /// <summary>One more row read; <paramref name="node"/> is the expansion it belongs to, or null for the page.</summary>
    public void Row(ExpandNode? node)
    {
        if (++_rows > limits.MaxResponseRows)
        {
            throw ODataException.BadRequest("LimitExceeded",
                $"The response would hold more than {limits.MaxResponseRows.ToString(System.Globalization.CultureInfo.InvariantCulture)} rows, counting expanded ones (MaxResponseRows); "
                + (node is null ? "ask for fewer with $top." : $"narrow the expansion with $top, e.g. $expand={node.Spec.Navigation.Name}($top=10)."),
                node is null ? "$top" : "$expand");
        }
    }

    /// <summary>JSON buffered for expanded rows.</summary>
    public void ChildBytes(long added)
    {
        _childBytes += added;
        Bytes(0);
    }

    /// <summary>Checks the expanded rows' JSON plus <paramref name="page"/> bytes of the response body.</summary>
    public void Bytes(long page)
    {
        if (_childBytes + page > limits.MaxResponseBytes)
        {
            throw ODataException.BadRequest("LimitExceeded",
                $"The response would be larger than {limits.MaxResponseBytes.ToString(System.Globalization.CultureInfo.InvariantCulture)} bytes (MaxResponseBytes); ask for less with $top, $select or the options of $expand.");
        }
    }
}

/// <summary>The children of one page for one navigation, written per parent key as pre-serialized JSON.</summary>
internal abstract class ChildBuffer
{
    public abstract Task ReadAsync(DbDataReader reader, ResponseBudget budget, CancellationToken cancellationToken);

    /// <summary>Writes <c>"Nav@odata.count"</c> (if asked) and <c>"Nav":[…]</c> or <c>"Nav":{…}|null</c> for the parent row.</summary>
    public abstract void WriteFor(Utf8JsonWriter writer, DbDataReader parent, int parentKeyOrdinal);
}

internal sealed class CollectionBuffer<TChild>(ExpandNode node, ChildLayout layout, ChildBuffer[] nested) : ChildBuffer
    where TChild : IODataEntity<TChild>
{
    private readonly Dictionary<RowKey, Entry> _byKey = [];

    public override async Task ReadAsync(DbDataReader reader, ResponseBudget budget, CancellationToken cancellationToken)
    {
        var spec = node.Spec;
        var childKind = node.Navigation.ChildKey.Kind;
        Utf8JsonWriter? w = null;
        var upTo = (long)spec.Skip + spec.Take;
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            budget.Row(node);
            if (!RowKey.TryRead(reader, layout.KeyOrdinal, childKind, out var key))
            {
                continue;
            }

            if (!_byKey.TryGetValue(key, out var e))
            {
                e = new Entry();
                if (layout.CountOrdinal >= 0)
                {
                    e.Count = reader.GetInt64(layout.CountOrdinal);
                }

                _byKey[key] = e;
            }

            var rn = reader.GetInt64(layout.RowNumberOrdinal);
            if (rn <= spec.Skip || rn > upTo)
            {
                continue;   // a row that only carries the count
            }

            var before = e.Json.WrittenCount;
            e.Json.Write(e.Rows++ == 0 ? "["u8 : ","u8);
            if (w is null)
            {
                w = new Utf8JsonWriter(e.Json);
            }
            else
            {
                w.Reset(e.Json);
            }

            w.WriteStartObject();
            TChild.WriteSelected(w, reader, layout.Ordinals);
            for (var i = 0; i < nested.Length; i++)
            {
                nested[i].WriteFor(w, reader, layout.NestedKeyOrdinals[i]);
            }

            w.WriteEndObject();
            w.Flush();
            budget.ChildBytes(e.Json.WrittenCount - before);
        }

        if (w is not null)
        {
            await w.DisposeAsync().ConfigureAwait(false);
        }

        foreach (var e in _byKey.Values)
        {
            e.Json.Write(e.Rows == 0 ? "[]"u8 : "]"u8);
        }
    }

    public override void WriteFor(Utf8JsonWriter writer, DbDataReader parent, int parentKeyOrdinal)
    {
        var nav = node.Spec.Navigation;
        Entry? e = null;
        var found = RowKey.TryRead(parent, parentKeyOrdinal, node.Navigation.ParentKey.Kind, out var key) && _byKey.TryGetValue(key, out e);
        if (node.Spec.Count)
        {
            writer.WriteNumber(nav.CountJsonName, found ? e!.Count : 0);
        }

        writer.WritePropertyName(nav.JsonName);
        if (found)
        {
            writer.WriteRawValue(e!.Json.WrittenSpan, skipInputValidation: true);
        }
        else
        {
            writer.WriteStartArray();
            writer.WriteEndArray();
        }
    }

    private sealed class Entry
    {
        public readonly ArrayBufferWriter<byte> Json = new(256);
        public long Count;
        public int Rows;
    }
}

internal sealed class SingleBuffer<TChild>(ExpandNode node, ChildLayout layout, ChildBuffer[] nested) : ChildBuffer
    where TChild : IODataEntity<TChild>
{
    private readonly Dictionary<RowKey, byte[]> _byKey = [];

    public override async Task ReadAsync(DbDataReader reader, ResponseBudget budget, CancellationToken cancellationToken)
    {
        var childKind = node.Navigation.ChildKey.Kind;
        var buffer = new ArrayBufferWriter<byte>(256);
        var w = new Utf8JsonWriter(buffer);
        await using (w.ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                budget.Row(node);
                if (!RowKey.TryRead(reader, layout.KeyOrdinal, childKind, out var key) || _byKey.ContainsKey(key))
                {
                    continue;
                }

                buffer.Clear();
                w.Reset(buffer);
                w.WriteStartObject();
                TChild.WriteSelected(w, reader, layout.Ordinals);
                for (var i = 0; i < nested.Length; i++)
                {
                    nested[i].WriteFor(w, reader, layout.NestedKeyOrdinals[i]);
                }

                w.WriteEndObject();
                w.Flush();
                budget.ChildBytes(buffer.WrittenCount);
                _byKey[key] = buffer.WrittenSpan.ToArray();
            }
        }
    }

    public override void WriteFor(Utf8JsonWriter writer, DbDataReader parent, int parentKeyOrdinal)
    {
        var nav = node.Spec.Navigation;
        if (RowKey.TryRead(parent, parentKeyOrdinal, node.Navigation.ParentKey.Kind, out var key) && _byKey.TryGetValue(key, out var json))
        {
            writer.WritePropertyName(nav.JsonName);
            writer.WriteRawValue(json, skipInputValidation: true);
        }
        else
        {
            writer.WriteNull(nav.JsonName);
        }
    }
}
