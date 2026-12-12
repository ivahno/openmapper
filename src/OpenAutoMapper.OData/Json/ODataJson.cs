using System.Buffers;
using System.Data.Common;
using System.Text.Json;
using OpenAutoMapper.Sql.Composition;

namespace OpenAutoMapper.OData.Json;

/// <summary>JSON envelope pieces, value writing by kind and the OData error body, with Utf8JsonWriter (no reflection).</summary>
internal static class ODataJson
{
    public static readonly JsonEncodedText Context = JsonEncodedText.Encode("@odata.context");
    public static readonly JsonEncodedText Count = JsonEncodedText.Encode("@odata.count");
    public static readonly JsonEncodedText NextLink = JsonEncodedText.Encode("@odata.nextLink");
    public static readonly JsonEncodedText Value = JsonEncodedText.Encode("value");

    public const string ContentType = "application/json; odata.metadata=minimal; odata.streaming=true";

    public const string ErrorContentType = "application/json; odata.metadata=minimal";

    /// <summary>
    /// Writes the member at <paramref name="ordinal"/> as a property, choosing by kind at runtime (for $apply output,
    /// whose shape is per request) what generated <c>WriteSelected</c> chooses at build time, with the same writers.
    /// </summary>
    public static void WriteMember(Utf8JsonWriter w, DbDataReader r, int ordinal, ODataMember member, ODataTimeZone? zone = null)
    {
        var name = member.JsonName;
        if (r.IsDBNull(ordinal))
        {
            w.WriteNull(name);
            return;
        }

        if (member.Enum is { } enumType)
        {
            GeneratedCodeSupport.WriteEnum(w, name, r, ordinal, enumType);
            return;
        }

        switch (member.Kind)
        {
            case ValueKind.Boolean:
                w.WriteBoolean(name, r.GetBoolean(ordinal));
                break;
            case ValueKind.Byte:
                w.WriteNumber(name, r.GetByte(ordinal));
                break;
            case ValueKind.Int16:
                w.WriteNumber(name, r.GetInt16(ordinal));
                break;
            case ValueKind.Int32:
                w.WriteNumber(name, r.GetInt32(ordinal));
                break;
            case ValueKind.Int64:
                w.WriteNumber(name, r.GetInt64(ordinal));
                break;
            case ValueKind.Single:
                GeneratedCodeSupport.WriteNumber(w, name, r.GetFloat(ordinal));
                break;
            case ValueKind.Double:
                GeneratedCodeSupport.WriteNumber(w, name, r.GetDouble(ordinal));
                break;
            case ValueKind.Decimal:
                w.WriteNumber(name, r.GetDecimal(ordinal));
                break;
            case ValueKind.String:
                w.WriteString(name, r.GetString(ordinal));
                break;
            case ValueKind.Guid:
                w.WriteString(name, r.GetGuid(ordinal));
                break;
            case ValueKind.DateTimeOffset:
                w.WriteString(name, r.GetFieldValue<DateTimeOffset>(ordinal));
                break;
            case ValueKind.DateTime:
                if (zone is null)
                {
                    GeneratedCodeSupport.WriteDateTime(w, name, r.GetDateTime(ordinal));
                }
                else
                {
                    zone.WriteDateTime(w, name, r.GetDateTime(ordinal));
                }

                break;
            case ValueKind.DateOnly:
                GeneratedCodeSupport.WriteDate(w, name, r.GetFieldValue<DateOnly>(ordinal));
                break;
            default:
                GeneratedCodeSupport.WriteTimeOfDay(w, name, r.GetFieldValue<TimeOnly>(ordinal));
                break;
        }
    }

    /// <summary>
    /// Precomputes the selected members in declaration order when a non-UTC time zone applies and at least one selected
    /// member is a DateTime; returns null otherwise so callers stay on the generated <c>T.WriteSelected</c> fast path.
    /// </summary>
    public static (int Ordinal, ODataMember Member)[]? SelectForZone<T>(ReadOnlySpan<int> ordinals, ODataTimeZone? zone)
        where T : IODataEntity<T>
    {
        if (zone is null || !T.EntityType.HasDateTimeMember)
        {
            return null;
        }

        var members = T.EntityType.Members;
        var count = 0;
        var hasSelectedDateTime = false;
        for (var i = 0; i < members.Length; i++)
        {
            if (ordinals[i] >= 0)
            {
                count++;
                if (members[i].Kind == ValueKind.DateTime && members[i].Enum is null)
                {
                    hasSelectedDateTime = true;
                }
            }
        }

        if (!hasSelectedDateTime)
        {
            return null;
        }

        var selected = new (int Ordinal, ODataMember Member)[count];
        var pos = 0;
        for (var i = 0; i < members.Length; i++)
        {
            if (ordinals[i] >= 0)
            {
                selected[pos++] = (ordinals[i], members[i]);
            }
        }

        return selected;
    }

    /// <summary>
    /// Writes the selected members of a row: the generated <c>WriteSelected</c>, unless <paramref name="zoned"/> holds
    /// the precomputed selected members for a non-UTC time zone with a selected DateTime member.
    /// </summary>
    public static void WriteSelected<T>(Utf8JsonWriter w, DbDataReader r, ReadOnlySpan<int> ordinals, (int Ordinal, ODataMember Member)[]? zoned, ODataTimeZone? zone)
        where T : IODataEntity<T>
    {
        if (zoned is null)
        {
            T.WriteSelected(w, r, ordinals);
            return;
        }

        for (var i = 0; i < zoned.Length; i++)
        {
            var (ordinal, member) = zoned[i];
            WriteMember(w, r, ordinal, member, zone);
        }
    }

    /// <summary><c>{"error":{"code","message","target"}}</c>.</summary>
    public static void WriteError(IBufferWriter<byte> output, string code, string message, string? target)
    {
        using var w = new Utf8JsonWriter(output);
        w.WriteStartObject();
        w.WriteStartObject("error");
        w.WriteString("code", code);
        w.WriteString("message", message);
        if (target is not null)
        {
            w.WriteString("target", target);
        }

        w.WriteEndObject();
        w.WriteEndObject();
        w.Flush();
    }
}

/// <summary>
/// A chunked <see cref="IBufferWriter{T}"/> over arrays rented from <see cref="ArrayPool{T}.Shared"/>: stays below the
/// Large Object Heap threshold (64 KiB chunks) even for multi-megabyte responses, enforces a byte budget before renting
/// past it, and clears written bytes on return so tenant payloads never linger in the shared pool.
/// </summary>
internal sealed class PooledBufferWriter : IBufferWriter<byte>, IDisposable
{
    private const int DefaultChunkSize = 64 * 1024;
    private readonly Action<long>? _checkTotalBytes;
    private List<(byte[] Buffer, int Length)>? _completed;
    private byte[] _current;
    private int _written;
    private long _completedBytes;

    public PooledBufferWriter(int initialCapacity = 16 * 1024, Action<long>? checkTotalBytes = null)
    {
        _current = ArrayPool<byte>.Shared.Rent(initialCapacity);
        _checkTotalBytes = checkTotalBytes;
    }

    public long TotalBytes => _completedBytes + _written;

    public int WrittenCount => (int)TotalBytes;

    /// <summary>Zero-copy when the response fits in one chunk (the common case); joins chunks otherwise (tests).</summary>
    public ReadOnlyMemory<byte> WrittenMemory
    {
        get
        {
            if (_completed is null || _completed.Count == 0)
            {
                return _current.AsMemory(0, _written);
            }

            var all = new byte[TotalBytes];
            var offset = 0;
            foreach (var (buf, len) in _completed)
            {
                buf.AsSpan(0, len).CopyTo(all.AsSpan(offset));
                offset += len;
            }

            _current.AsSpan(0, _written).CopyTo(all.AsSpan(offset));
            return all;
        }
    }

    public void Advance(int count)
    {
        _written += count;
        _checkTotalBytes?.Invoke(_completedBytes + _written);
    }

    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        Ensure(sizeHint);
        return _current.AsMemory(_written);
    }

    public Span<byte> GetSpan(int sizeHint = 0)
    {
        Ensure(sizeHint);
        return _current.AsSpan(_written);
    }

    public async Task WriteToAsync(Stream stream, CancellationToken ct)
    {
        if (_completed is not null)
        {
            for (var i = 0; i < _completed.Count; i++)
            {
                var (buf, len) = _completed[i];
                if (len > 0)
                {
                    await stream.WriteAsync(buf.AsMemory(0, len), ct).ConfigureAwait(false);
                }
            }
        }

        if (_written > 0)
        {
            await stream.WriteAsync(_current.AsMemory(0, _written), ct).ConfigureAwait(false);
        }
    }

    private void Ensure(int sizeHint)
    {
        var needed = Math.Max(sizeHint, 1);
        if (needed > 1024)
        {
            _checkTotalBytes?.Invoke(_completedBytes + _written + needed);
        }

        if (_written + needed <= _current.Length)
        {
            return;
        }

        _checkTotalBytes?.Invoke(_completedBytes + _written + needed);
        if (_written > 0)
        {
            (_completed ??= []).Add((_current, _written));
            _completedBytes += _written;
        }
        else if (_current.Length > 0)
        {
            ArrayPool<byte>.Shared.Return(_current);
        }

        var nextSize = Math.Max(needed, DefaultChunkSize);
        _current = ArrayPool<byte>.Shared.Rent(nextSize);
        _written = 0;
    }

    public void Dispose()
    {
        if (_completed is { } completed)
        {
            _completed = null;
            for (var i = 0; i < completed.Count; i++)
            {
                var (buf, len) = completed[i];
                buf.AsSpan(0, len).Clear();
                ArrayPool<byte>.Shared.Return(buf);
            }
        }

        var current = _current;
        var written = _written;
        _current = [];
        _written = 0;
        _completedBytes = 0;
        if (current.Length > 0)
        {
            if (written > 0)
            {
                current.AsSpan(0, written).Clear();
            }

            ArrayPool<byte>.Shared.Return(current);
        }
    }
}
