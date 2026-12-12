using System;
using System.Buffers;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace OpenAutoMapper.Sql;

/// <summary>
/// Writes a list parameter as one JSON array (1.3.2 S5), for the code the SQL generators write: values with invariant
/// culture, a <c>DateTime</c> as its stored value in ISO 8601 (its <c>Kind</c> isn't applied, as a <c>DateTime</c>
/// parameter is sent), a <c>DateOnly</c> as <c>yyyy-MM-dd</c>, a <c>Guid</c> as <c>D</c>. No reflection. Text other than
/// the JSON syntax characters is written as is (a SQL parameter, not HTML); the list is built in memory as one string.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class SqlJson
{
    /// <summary>The JSON array of <paramref name="items"/>, each written by <paramref name="writeItem"/>.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="items"/> is null.</exception>
    public static string Array<T>(IEnumerable<T> items, Action<Utf8JsonWriter, T> writeItem, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(items, parameterName);
        ArgumentNullException.ThrowIfNull(writeItem);
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            writer.WriteStartArray();
            foreach (var item in items)
            {
                writeItem(writer, item);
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
        writer.WriteStringValue(value.ToString(milliseconds ? "yyyy'-'MM'-'dd'T'HH':'mm':'ss'.'fff" : "yyyy'-'MM'-'dd'T'HH':'mm':'ss'.'fffffff", CultureInfo.InvariantCulture));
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

        writer.WriteStringValue(value.ToString("yyyy'-'MM'-'dd'T'HH':'mm':'ss'.'fffffff'Z'", CultureInfo.InvariantCulture));
    }

    /// <summary>A <c>DateOnly</c> as <c>yyyy-MM-dd</c>.</summary>
    public static void WriteDateOnly(Utf8JsonWriter writer, DateOnly value)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteStringValue(value.ToString("yyyy'-'MM'-'dd", CultureInfo.InvariantCulture));
    }

    /// <summary>The exception for a null row in a list of rows.</summary>
    public static ArgumentException NullRow(string parameterName) => new("The list holds a null row.", parameterName);
}
