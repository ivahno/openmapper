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
    public static void WriteMember(Utf8JsonWriter w, DbDataReader r, int ordinal, ODataMember member)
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
                GeneratedCodeSupport.WriteDateTime(w, name, r.GetDateTime(ordinal));
                break;
            case ValueKind.DateOnly:
                GeneratedCodeSupport.WriteDate(w, name, r.GetFieldValue<DateOnly>(ordinal));
                break;
            default:
                GeneratedCodeSupport.WriteTimeOfDay(w, name, r.GetFieldValue<TimeOnly>(ordinal));
                break;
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

/// <summary>An <see cref="IBufferWriter{T}"/> over arrays rented from <see cref="ArrayPool{T}.Shared"/>.</summary>
internal sealed class PooledBufferWriter : IBufferWriter<byte>, IDisposable
{
    private byte[] _buffer;
    private int _written;

    public PooledBufferWriter(int initialCapacity = 16 * 1024)
    {
        _buffer = ArrayPool<byte>.Shared.Rent(initialCapacity);
    }

    public ReadOnlyMemory<byte> WrittenMemory => _buffer.AsMemory(0, _written);

    public int WrittenCount => _written;

    public void Advance(int count) => _written += count;

    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        Ensure(sizeHint);
        return _buffer.AsMemory(_written);
    }

    public Span<byte> GetSpan(int sizeHint = 0)
    {
        Ensure(sizeHint);
        return _buffer.AsSpan(_written);
    }

    private void Ensure(int sizeHint)
    {
        var needed = _written + Math.Max(sizeHint, 1);
        if (needed <= _buffer.Length)
        {
            return;
        }

        var bigger = ArrayPool<byte>.Shared.Rent(Math.Max(needed, _buffer.Length * 2));
        _buffer.AsSpan(0, _written).CopyTo(bigger);
        ArrayPool<byte>.Shared.Return(_buffer);
        _buffer = bigger;
    }

    public void Dispose()
    {
        var buffer = _buffer;
        _buffer = [];
        _written = 0;
        if (buffer.Length > 0)
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
