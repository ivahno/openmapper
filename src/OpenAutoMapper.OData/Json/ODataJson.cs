using System.Buffers;
using System.Data.Common;
using System.Globalization;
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
    /// Writes the value at <paramref name="ordinal"/> by kind (for $apply output, whose shape is per request). An enum
    /// is written as its member name, whether the column holds names (<paramref name="enumAsText"/>) or numbers.
    /// </summary>
    public static void WriteValue(Utf8JsonWriter w, DbDataReader r, int ordinal, ValueKind kind, ODataEnumType? enumType, bool enumAsText)
    {
        if (r.IsDBNull(ordinal))
        {
            w.WriteNullValue();
            return;
        }

        if (enumType is not null)
        {
            if (enumAsText)
            {
                w.WriteStringValue(r.GetString(ordinal));
                return;
            }

            var number = kind switch
            {
                ValueKind.Byte => r.GetByte(ordinal),
                ValueKind.Int16 => r.GetInt16(ordinal),
                ValueKind.Int32 => r.GetInt32(ordinal),
                ValueKind.Int64 => r.GetInt64(ordinal),
                _ => throw new InvalidOperationException($"An enum with underlying kind {kind} is not supported."),
            };
            w.WriteStringValue(EnumName(enumType, number));
            return;
        }

        switch (kind)
        {
            case ValueKind.Boolean:
                w.WriteBooleanValue(r.GetBoolean(ordinal));
                break;
            case ValueKind.Byte:
                w.WriteNumberValue(r.GetByte(ordinal));
                break;
            case ValueKind.Int16:
                w.WriteNumberValue(r.GetInt16(ordinal));
                break;
            case ValueKind.Int32:
                w.WriteNumberValue(r.GetInt32(ordinal));
                break;
            case ValueKind.Int64:
                w.WriteNumberValue(r.GetInt64(ordinal));
                break;
            case ValueKind.Single:
                WriteFloating(w, r.GetFloat(ordinal));
                break;
            case ValueKind.Double:
                WriteFloating(w, r.GetDouble(ordinal));
                break;
            case ValueKind.Decimal:
                w.WriteNumberValue(r.GetDecimal(ordinal));
                break;
            case ValueKind.String:
                w.WriteStringValue(r.GetString(ordinal));
                break;
            case ValueKind.Guid:
                w.WriteStringValue(r.GetGuid(ordinal));
                break;
            case ValueKind.DateTimeOffset:
                w.WriteStringValue(r.GetFieldValue<DateTimeOffset>(ordinal));
                break;
            case ValueKind.DateTime:
                // Edm.DateTimeOffset; a DateTime without an offset is taken as UTC.
                w.WriteStringValue(new DateTimeOffset(DateTime.SpecifyKind(r.GetDateTime(ordinal), DateTimeKind.Unspecified), TimeSpan.Zero));
                break;
            case ValueKind.DateOnly:
                w.WriteStringValue(r.GetFieldValue<DateOnly>(ordinal).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                break;
            case ValueKind.TimeOnly:
                w.WriteStringValue(r.GetFieldValue<TimeOnly>(ordinal).ToString("HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture));
                break;
            default:
                throw new InvalidOperationException($"Value kind {kind} is not supported.");
        }
    }

    /// <summary>A member's name; a combination of flag members as "A,B"; else the number.</summary>
    internal static string EnumName(ODataEnumType type, long value)
    {
        if (type.NameOf(value) is { } name)
        {
            return name;
        }

        var parts = new List<string>();
        var covered = 0L;
        for (var i = 0; i < type.Values.Length; i++)
        {
            var v = type.Values[i];
            if (v != 0 && (v & (v - 1)) == 0 && (value & v) == v)
            {
                parts.Add(type.Names[i]);
                covered |= v;
            }
        }

        return covered == value && parts.Count > 0 ? string.Join(',', parts) : value.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>OData JSON writes NaN and infinities as the strings "NaN", "INF" and "-INF".</summary>
    private static void WriteFloating(Utf8JsonWriter w, double value)
    {
        if (double.IsNaN(value))
        {
            w.WriteStringValue("NaN");
        }
        else if (double.IsPositiveInfinity(value))
        {
            w.WriteStringValue("INF");
        }
        else if (double.IsNegativeInfinity(value))
        {
            w.WriteStringValue("-INF");
        }
        else
        {
            w.WriteNumberValue(value);
        }
    }

    private static void WriteFloating(Utf8JsonWriter w, float value)
    {
        if (float.IsFinite(value))
        {
            w.WriteNumberValue(value);
        }
        else
        {
            WriteFloating(w, (double)value);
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
