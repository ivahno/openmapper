using System.ComponentModel;
using System.Data.Common;
using System.Globalization;
using System.Text.Json;

namespace OpenAutoMapper.OData;

/// <summary>
/// What the OData generator's code calls for values Utf8JsonWriter and DbDataReader don't write or read the way OData
/// JSON needs them (OData JSON Format 4.01 §7.1). Not meant to be called directly.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class GeneratedCodeSupport
{
    /// <summary>A double as a JSON number; NaN, INF and -INF as strings.</summary>
    public static void WriteNumber(Utf8JsonWriter writer, JsonEncodedText name, double value)
    {
        if (double.IsFinite(value))
        {
            writer.WriteNumber(name, value);
        }
        else
        {
            writer.WriteString(name, double.IsNaN(value) ? "NaN" : value > 0 ? "INF" : "-INF");
        }
    }

    /// <summary>A float as a JSON number (its shortest round-trip form); NaN, INF and -INF as strings.</summary>
    public static void WriteNumber(Utf8JsonWriter writer, JsonEncodedText name, float value)
    {
        if (float.IsFinite(value))
        {
            writer.WriteNumber(name, value);
        }
        else
        {
            writer.WriteString(name, float.IsNaN(value) ? "NaN" : value > 0 ? "INF" : "-INF");
        }
    }

    /// <summary>
    /// A DateTime as an Edm.DateTimeOffset at offset zero, its ticks unchanged and its Kind ignored, as
    /// <c>SqlValue.Of(DateTime)</c> keeps it.
    /// </summary>
    public static void WriteDateTime(Utf8JsonWriter writer, JsonEncodedText name, DateTime value) =>
        writer.WriteString(name, new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Unspecified), TimeSpan.Zero));

    /// <summary>An Edm.Date: yyyy-MM-dd.</summary>
    public static void WriteDate(Utf8JsonWriter writer, JsonEncodedText name, DateOnly value)
    {
        Span<char> text = stackalloc char[10];
        value.TryFormat(text, out var length, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        writer.WriteString(name, text[..length]);
    }

    /// <summary>An Edm.TimeOfDay: HH:mm:ss, with the fraction of a second when it isn't zero.</summary>
    public static void WriteTimeOfDay(Utf8JsonWriter writer, JsonEncodedText name, TimeOnly value)
    {
        Span<char> text = stackalloc char[16];
        value.TryFormat(text, out var length, "HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture);
        writer.WriteString(name, text[..length]);
    }

    /// <summary>
    /// An enum value as OData JSON writes it (<see cref="ODataEnumType.Format"/>): a member's name, a flags combination
    /// as names joined by commas, else the number in a string, as OData allows.
    /// </summary>
    public static void WriteEnum(Utf8JsonWriter writer, JsonEncodedText name, DbDataReader reader, int ordinal, ODataEnumType type) =>
        writer.WriteString(name, type.Format(ReadEnum(reader, ordinal)));

    /// <summary>The number an enum column holds, whatever integer type the database returns it as.</summary>
    public static long ReadEnum(DbDataReader reader, int ordinal) => Type.GetTypeCode(reader.GetFieldType(ordinal)) switch
    {
        TypeCode.Byte => reader.GetByte(ordinal),
        TypeCode.Int16 => reader.GetInt16(ordinal),
        TypeCode.Int32 => reader.GetInt32(ordinal),
        TypeCode.Decimal => (long)reader.GetDecimal(ordinal),
        _ => reader.GetInt64(ordinal),
    };
}
