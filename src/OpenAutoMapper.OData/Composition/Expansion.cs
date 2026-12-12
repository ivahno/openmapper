using System.Buffers;
using System.Data.Common;
using System.Text.Json;
using OpenAutoMapper.OData.Json;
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
/// target type, from the request's session and user. Types are told apart by instance: each view model's member table
/// is one static instance, so two view models of the same OData name stay apart.
/// </summary>
internal sealed class NavigationSources
{
    private readonly Func<ODataEntityType, NavigationSource> _resolve;
    private readonly Dictionary<ODataEntityType, NavigationSource> _byType = new(ReferenceEqualityComparer.Instance);

    public NavigationSources(Func<ODataEntityType, NavigationSource> resolve, ODataEntityType rootType, NavigationSource root)
    {
        _resolve = resolve;
        _byType[rootType] = root;
    }

    public NavigationSource For(ODataNavigation navigation)
    {
        var target = navigation.Target;
        if (!_byType.TryGetValue(target, out var source))
        {
            source = _byType[target] = _resolve(target);
        }

        return source;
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
    public static readonly RowLayout Empty = new([], [], []);

    public int[] Ordinals { get; } = ordinals;

    /// <summary>Aligned with the root expansion nodes.</summary>
    public int[] ParentKeyOrdinals { get; } = parentKeyOrdinals;

    /// <summary>For $apply output: each selected member and its ordinal.</summary>
    public (ODataMember Member, int Ordinal)[] ApplyColumns { get; } = applyColumns;

    /// <summary>For a page hook: each key member's ordinal, in the key's order (empty without one).</summary>
    public int[] KeyOrdinals { get; init; } = [];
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

    /// <summary>The service's zone for DateTime members (null: UTC).</summary>
    public ODataTimeZone? DateTimeZone { get; init; }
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

/// <summary>The children of one page for one navigation, written per parent key as pre-serialized JSON in pooled slabs.</summary>
internal abstract class ChildBuffer : IDisposable
{
    public abstract Task ReadAsync(DbDataReader reader, ResponseBudget budget, CancellationToken cancellationToken);

    /// <summary>Writes <c>"Nav@odata.count"</c> (if asked) and <c>"Nav":[…]</c> or <c>"Nav":{…}|null</c> for the parent row.</summary>
    public abstract void WriteFor(Utf8JsonWriter writer, DbDataReader parent, int parentKeyOrdinal);

    public abstract void Dispose();
}

/// <summary>
/// Pooled slab storage for contiguous UTF-8 JSON slices (one per parent key in <see cref="ChildBuffer"/>): avoids
/// per-parent <see cref="ArrayBufferWriter{T}"/> and per-row <c>byte[]</c> allocations, stays off the LOH for normal
/// payloads, and clears all pooled slices on <see cref="Dispose"/>.
/// </summary>
internal sealed class PooledSlabBuffer : IBufferWriter<byte>, IDisposable
{
    private const int SlabSize = 64 * 1024;
    private readonly List<(byte[] Buffer, int Used)> _slabs = [];
    private byte[] _current;
    private int _offset;
    private int _start;

    public PooledSlabBuffer(int initialCapacity = 8 * 1024)
    {
        _current = ArrayPool<byte>.Shared.Rent(initialCapacity);
    }

    public void BeginSlice() => _start = _offset;

    public int CurrentSliceLength => _offset - _start;

    public (byte[] Buffer, int Offset, int Length) EndSlice() => (_current, _start, _offset - _start);

    public void Advance(int count) => _offset += count;

    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        Ensure(sizeHint);
        return _current.AsMemory(_offset);
    }

    public Span<byte> GetSpan(int sizeHint = 0)
    {
        Ensure(sizeHint);
        return _current.AsSpan(_offset);
    }

    private void Ensure(int sizeHint)
    {
        var needed = Math.Max(sizeHint, 1);
        if (_offset + needed <= _current.Length)
        {
            return;
        }

        // Preserve any finished slices in _current before moving the in-progress slice to a fresh slab.
        var inProgress = _offset - _start;
        var nextSize = Math.Max(SlabSize, inProgress + needed);
        if (nextSize == _current.Length && inProgress > 0)
        {
            nextSize = Math.Max(inProgress + needed, _current.Length * 2);
        }

        var next = ArrayPool<byte>.Shared.Rent(nextSize);
        if (inProgress > 0)
        {
            _current.AsSpan(_start, inProgress).CopyTo(next);
            _current.AsSpan(_start, inProgress).Clear();
        }

        if (_start > 0)
        {
            _slabs.Add((_current, _start));
        }
        else if (_current.Length > 0)
        {
            ArrayPool<byte>.Shared.Return(_current);
        }

        _current = next;
        _start = 0;
        _offset = inProgress;
    }

    public void Dispose()
    {
        for (var i = 0; i < _slabs.Count; i++)
        {
            var (buf, used) = _slabs[i];
            if (used > 0)
            {
                buf.AsSpan(0, used).Clear();
            }

            ArrayPool<byte>.Shared.Return(buf);
        }

        _slabs.Clear();
        var current = _current;
        var usedCurrent = _offset;
        _current = [];
        _offset = 0;
        _start = 0;
        if (current.Length > 0)
        {
            if (usedCurrent > 0)
            {
                current.AsSpan(0, usedCurrent).Clear();
            }

            ArrayPool<byte>.Shared.Return(current);
        }
    }
}

internal sealed class CollectionBuffer<TChild>(ExpandNode node, ChildLayout layout, ChildBuffer[] nested) : ChildBuffer
    where TChild : IODataEntity<TChild>
{
    private readonly Dictionary<RowKey, Slice> _byKey = [];
    private readonly (int Ordinal, ODataMember Member)[]? _zoned = ODataJson.SelectForZone<TChild>(layout.Ordinals, layout.DateTimeZone);
    private PooledSlabBuffer? _slab;
    private Dictionary<RowKey, ArrayBufferWriter<byte>>? _nonContiguous;

    private readonly record struct Slice(byte[]? Buffer, int Offset, int Length, long Count);

    public override async Task ReadAsync(DbDataReader reader, ResponseBudget budget, CancellationToken cancellationToken)
    {
        var spec = node.Spec;
        var childKind = node.Navigation.ChildKey.Kind;
        var upTo = (long)spec.Skip + spec.Take;
        var slab = _slab = new PooledSlabBuffer();
        using var w = new Utf8JsonWriter(slab);

        var hasActive = false;
        RowKey activeKey = default;
        long activeCount = 0;
        var activeRows = 0;

        void FinishActive()
        {
            if (!hasActive)
            {
                return;
            }

            if (activeRows > 0)
            {
                w.WriteEndArray();
                w.Flush();
                var (buf, off, len) = slab.EndSlice();
                _byKey[activeKey] = new Slice(buf, off, len, activeCount);
                budget.ChildBytes(1);   // closing ']'
            }
            else
            {
                _byKey[activeKey] = new Slice(null, 0, 0, activeCount);
            }

            hasActive = false;
            activeRows = 0;
        }

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            budget.Row(node);
            if (!RowKey.TryRead(reader, layout.KeyOrdinal, childKind, out var key))
            {
                continue;
            }

            var rn = reader.GetInt64(layout.RowNumberOrdinal);
            var inPage = rn > spec.Skip && rn <= upTo;

            if (!hasActive || !activeKey.Equals(key))
            {
                if (_byKey.ContainsKey(key))
                {
                    // Rare fallback if database collation interleaved distinct byte sequences of a string key.
                    FinishActive();
                    AppendNonContiguous(key, reader, inPage, budget);
                    continue;
                }

                FinishActive();
                hasActive = true;
                activeKey = key;
                activeCount = layout.CountOrdinal >= 0 ? reader.GetInt64(layout.CountOrdinal) : 0;
                activeRows = 0;
            }

            if (!inPage)
            {
                continue;   // a row that only carries the count
            }

            var before = slab.CurrentSliceLength;
            if (activeRows == 0)
            {
                slab.BeginSlice();
                before = 0;
                w.Reset(slab);
                w.WriteStartArray();
            }

            w.WriteStartObject();
            ODataJson.WriteSelected<TChild>(w, reader, layout.Ordinals, _zoned, layout.DateTimeZone);
            for (var i = 0; i < nested.Length; i++)
            {
                nested[i].WriteFor(w, reader, layout.NestedKeyOrdinals[i]);
            }

            w.WriteEndObject();
            w.Flush();
            activeRows++;
            budget.ChildBytes(slab.CurrentSliceLength - before);
        }

        FinishActive();
        if (_nonContiguous is not null)
        {
            foreach (var extra in _nonContiguous.Values)
            {
                extra.Write("]"u8);
            }
        }
    }

    private void AppendNonContiguous(RowKey key, DbDataReader reader, bool inPage, ResponseBudget budget)
    {
        if (!inPage)
        {
            return;
        }

        _nonContiguous ??= [];
        if (!_nonContiguous.TryGetValue(key, out var extra))
        {
            var prev = _byKey[key];
            extra = new ArrayBufferWriter<byte>(Math.Max(256, prev.Length + 64));
            if (prev.Buffer is not null && prev.Length > 1)
            {
                // Copy everything up to (excluding) the closing ']'.
                extra.Write(prev.Buffer.AsSpan(prev.Offset, prev.Length - 1));
                extra.Write(","u8);
            }
            else
            {
                extra.Write("["u8);
            }

            _nonContiguous[key] = extra;
        }
        else
        {
            extra.Write(","u8);
        }

        var before = extra.WrittenCount;
        using var w = new Utf8JsonWriter(extra);
        w.WriteStartObject();
        ODataJson.WriteSelected<TChild>(w, reader, layout.Ordinals, _zoned, layout.DateTimeZone);
        for (var i = 0; i < nested.Length; i++)
        {
            nested[i].WriteFor(w, reader, layout.NestedKeyOrdinals[i]);
        }

        w.WriteEndObject();
        w.Flush();
        budget.ChildBytes(extra.WrittenCount - before);
    }

    public override void WriteFor(Utf8JsonWriter writer, DbDataReader parent, int parentKeyOrdinal)
    {
        var nav = node.Spec.Navigation;
        Slice slice = default;
        var found = RowKey.TryRead(parent, parentKeyOrdinal, node.Navigation.ParentKey.Kind, out var key) && _byKey.TryGetValue(key, out slice);
        if (node.Spec.Count)
        {
            writer.WriteNumber(nav.CountJsonName, found ? slice.Count : 0);
        }

        writer.WritePropertyName(nav.JsonName);
        if (found)
        {
            if (_nonContiguous is not null && _nonContiguous.TryGetValue(key, out var extra))
            {
                writer.WriteRawValue(extra.WrittenSpan, skipInputValidation: true);
            }
            else if (slice.Buffer is not null)
            {
                writer.WriteRawValue(slice.Buffer.AsSpan(slice.Offset, slice.Length), skipInputValidation: true);
            }
            else
            {
                writer.WriteStartArray();
                writer.WriteEndArray();
            }
        }
        else
        {
            writer.WriteStartArray();
            writer.WriteEndArray();
        }
    }

    public override void Dispose()
    {
        _slab?.Dispose();
        _slab = null;
        _nonContiguous = null;
    }
}

internal sealed class SingleBuffer<TChild>(ExpandNode node, ChildLayout layout, ChildBuffer[] nested) : ChildBuffer
    where TChild : IODataEntity<TChild>
{
    private readonly Dictionary<RowKey, (byte[] Buffer, int Offset, int Length)> _byKey = [];
    private readonly (int Ordinal, ODataMember Member)[]? _zoned = ODataJson.SelectForZone<TChild>(layout.Ordinals, layout.DateTimeZone);
    private PooledSlabBuffer? _slab;

    public override async Task ReadAsync(DbDataReader reader, ResponseBudget budget, CancellationToken cancellationToken)
    {
        var childKind = node.Navigation.ChildKey.Kind;
        var slab = _slab = new PooledSlabBuffer();
        using var w = new Utf8JsonWriter(slab);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            budget.Row(node);
            if (!RowKey.TryRead(reader, layout.KeyOrdinal, childKind, out var key) || _byKey.ContainsKey(key))
            {
                continue;
            }

            slab.BeginSlice();
            w.Reset(slab);
            w.WriteStartObject();
            ODataJson.WriteSelected<TChild>(w, reader, layout.Ordinals, _zoned, layout.DateTimeZone);
            for (var i = 0; i < nested.Length; i++)
            {
                nested[i].WriteFor(w, reader, layout.NestedKeyOrdinals[i]);
            }

            w.WriteEndObject();
            w.Flush();
            var slice = slab.EndSlice();
            budget.ChildBytes(slice.Length);
            _byKey[key] = slice;
        }
    }

    public override void WriteFor(Utf8JsonWriter writer, DbDataReader parent, int parentKeyOrdinal)
    {
        var nav = node.Spec.Navigation;
        if (RowKey.TryRead(parent, parentKeyOrdinal, node.Navigation.ParentKey.Kind, out var key) && _byKey.TryGetValue(key, out var slice))
        {
            writer.WritePropertyName(nav.JsonName);
            writer.WriteRawValue(slice.Buffer.AsSpan(slice.Offset, slice.Length), skipInputValidation: true);
        }
        else
        {
            writer.WriteNull(nav.JsonName);
        }
    }

    public override void Dispose()
    {
        _slab?.Dispose();
        _slab = null;
    }
}
