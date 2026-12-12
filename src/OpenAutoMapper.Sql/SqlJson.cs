using System;
using System.Buffers;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace OpenAutoMapper.Sql;

/// <summary>
/// Writes a list parameter as one JSON array (1.4.0 S5), for the code the SQL generators write: values with invariant
/// culture, a <c>DateTime</c> as its stored value in ISO 8601 (its <c>Kind</c> isn't applied, as a <c>DateTime</c>
/// parameter is sent), a <c>DateOnly</c> as <c>yyyy-MM-dd</c>, a <c>Guid</c> as <c>D</c>. No reflection. Text other than
/// the JSON syntax characters is written as is (a SQL parameter, not HTML); the list is built in memory as one string
/// using pooled buffers cleared on return.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class SqlJson
{
    private static readonly JsonWriterOptions _writerOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        SkipValidation = true,
    };

    /// <summary>The JSON array of <paramref name="items"/>, each written by <paramref name="writeItem"/>.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="items"/> is null.</exception>
    public static string Array<T>(IEnumerable<T> items, Action<Utf8JsonWriter, T> writeItem, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(items, parameterName);
        ArgumentNullException.ThrowIfNull(writeItem);
        if (items.TryGetNonEnumeratedCount(out var count) && count == 0)
        {
            return "[]";
        }

        var initialCapacity = count > 0 ? Math.Clamp(count * 16, 256, 64 * 1024) : 256;
        using var buffer = new PooledByteWriter(initialCapacity);
        using (var writer = new Utf8JsonWriter(buffer, _writerOptions))
        {
            writer.WriteStartArray();
            if (items is T[] array)
            {
                for (var i = 0; i < array.Length; i++)
                {
                    writeItem(writer, array[i]);
                }
            }
            else if (items is List<T> list)
            {
                var span = CollectionsMarshal.AsSpan(list);
                for (var i = 0; i < span.Length; i++)
                {
                    writeItem(writer, span[i]);
                }
            }
            else
            {
                foreach (var item in items)
                {
                    writeItem(writer, item);
                }
            }

            writer.WriteEndArray();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>
    /// A <c>DateTime</c> as <c>yyyy-MM-ddTHH:mm:ss.fffffff</c>, or with three fractional digits when
    /// <paramref name="milliseconds"/> (SQL Server's <c>datetime</c> and <c>smalldatetime</c> refuse more).
    /// </summary>
    public static void WriteDateTime(Utf8JsonWriter writer, DateTime value, bool milliseconds)
    {
        ArgumentNullException.ThrowIfNull(writer);
        Span<byte> buf = stackalloc byte[32];
        var format = milliseconds ? "yyyy'-'MM'-'dd'T'HH':'mm':'ss'.'fff" : "yyyy'-'MM'-'dd'T'HH':'mm':'ss'.'fffffff";
        value.TryFormat(buf, out var written, format, CultureInfo.InvariantCulture);
        writer.WriteStringValue(buf[..written]);
    }

    /// <summary>
    /// A <c>DateTime</c> as an instant in UTC, <c>yyyy-MM-ddTHH:mm:ss.fffffffZ</c>, for a PostgreSQL <c>timestamptz</c>.
    /// As Npgsql, only a <c>DateTime</c> of <c>Kind</c> <c>Utc</c> is written: another one is an
    /// <see cref="ArgumentException"/>, rather than an instant the session's time zone would decide.
    /// </summary>
    public static void WriteDateTimeUtc(Utf8JsonWriter writer, DateTime value)
    {
        ArgumentNullException.ThrowIfNull(writer);
        if (value.Kind != DateTimeKind.Utc)
        {
            throw new ArgumentException($"A DateTime written to a timestamptz column must have Kind Utc, as Npgsql requires; this one is {value.Kind}.", nameof(value));
        }

        Span<byte> buf = stackalloc byte[32];
        value.TryFormat(buf, out var written, "yyyy'-'MM'-'dd'T'HH':'mm':'ss'.'fffffff'Z'", CultureInfo.InvariantCulture);
        writer.WriteStringValue(buf[..written]);
    }

    /// <summary>A <c>DateOnly</c> as <c>yyyy-MM-dd</c>.</summary>
    public static void WriteDateOnly(Utf8JsonWriter writer, DateOnly value)
    {
        ArgumentNullException.ThrowIfNull(writer);
        Span<byte> buf = stackalloc byte[16];
        value.TryFormat(buf, out var written, "yyyy'-'MM'-'dd", CultureInfo.InvariantCulture);
        writer.WriteStringValue(buf[..written]);
    }

    /// <summary>The exception for a null row in a list of rows.</summary>
    public static ArgumentException NullRow(string parameterName) => new("The list holds a null row.", parameterName);
}

/// <summary>Contiguous pooled byte buffer for JSON serialization, cleared on resize and disposal.</summary>
file sealed class PooledByteWriter(int initialCapacity) : IBufferWriter<byte>, IDisposable
{
    private byte[] _buffer = ArrayPool<byte>.Shared.Rent(initialCapacity);
    private int _written;

    public ReadOnlySpan<byte> WrittenSpan => _buffer.AsSpan(0, _written);

    public void Advance(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (_written > _buffer.Length - count)
        {
            throw new InvalidOperationException("Cannot advance past the end of the buffer.");
        }

        _written += count;
    }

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
        var needed = sizeHint <= 0 ? 1 : sizeHint;
        if (_buffer.Length - _written >= needed)
        {
            return;
        }

        var required = checked(_written + needed);
        var nextSize = _buffer.Length * 2;
        if ((uint)nextSize < (uint)required)
        {
            nextSize = required;
        }

        var next = ArrayPool<byte>.Shared.Rent(nextSize);
        _buffer.AsSpan(0, _written).CopyTo(next);
        Array.Clear(_buffer, 0, _written);
        ArrayPool<byte>.Shared.Return(_buffer);
        _buffer = next;
    }

    public void Dispose()
    {
        var buffer = _buffer;
        if (buffer.Length == 0)
        {
            return;
        }

        Array.Clear(buffer, 0, _written);
        ArrayPool<byte>.Shared.Return(buffer);
        _buffer = [];
        _written = 0;
    }
}
