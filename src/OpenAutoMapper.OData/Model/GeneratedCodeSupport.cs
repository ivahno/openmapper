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
    /// An enum member by name, whether the column holds the name as text or the value as a number. A value that isn't
    /// a member is written as its number in a string (a flags value as its members joined by commas), as OData allows.
    /// </summary>
    public static void WriteEnum(Utf8JsonWriter writer, JsonEncodedText name, DbDataReader reader, int ordinal, ODataEnumType type, bool isFlags)
    {
        var fieldType = reader.GetFieldType(ordinal);
        if (fieldType == typeof(string))
        {
            writer.WriteString(name, reader.GetString(ordinal));
        }
        else
        {
            writer.WriteString(name, EnumName(type, ReadInteger(reader, ordinal, fieldType), isFlags));
        }
    }

    /// <summary>The value of an enum column, whether it holds the member's name (or names joined by commas) or its number.</summary>
    /// <exception cref="FormatException">The text names no member of the enum type.</exception>
    public static long ReadEnum(DbDataReader reader, int ordinal, ODataEnumType type)
    {
        var fieldType = reader.GetFieldType(ordinal);
        return fieldType == typeof(string) ? EnumValue(type, reader.GetString(ordinal)) : ReadInteger(reader, ordinal, fieldType);
    }

    /// <summary>The name of an enum value: a member's name, a flags value's members joined by commas, else the number.</summary>
    public static string EnumName(ODataEnumType type, long value, bool isFlags)
    {
        if (type.NameOf(value) is { } member)
        {
            return member;
        }

        if (isFlags && value != 0)
        {
            var names = new List<string>();
            var rest = value;
            for (var i = 0; i < type.Values.Length; i++)
            {
                var bits = type.Values[i];
                if (bits != 0 && (rest & bits) == bits)
                {
                    names.Add(type.Names[i]);
                    rest &= ~bits;
                }
            }

            if (rest == 0)
            {
                return string.Join(",", names);
            }
        }

        return value.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>The value of a member name, of names joined by commas (flags), or of a number.</summary>
    /// <exception cref="FormatException">The text names no member of the enum type.</exception>
    public static long EnumValue(ODataEnumType type, string text)
    {
        if (type.ValueOf(text) is { } value)
        {
            return value;
        }

        long result = 0;
        foreach (var part in text.Split(','))
        {
            var trimmed = part.Trim();
            if (type.ValueOf(trimmed) is { } member)
            {
                result |= member;
            }
            else if (long.TryParse(trimmed, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number))
            {
                result |= number;
            }
            else
            {
                throw new FormatException($"'{text}' is not a member of {type.FullName}.");
            }
        }

        return result;
    }

    private static long ReadInteger(DbDataReader reader, int ordinal, Type fieldType) => Type.GetTypeCode(fieldType) switch
    {
        TypeCode.Byte => reader.GetByte(ordinal),
        TypeCode.Int16 => reader.GetInt16(ordinal),
        TypeCode.Int32 => reader.GetInt32(ordinal),
        TypeCode.Decimal => (long)reader.GetDecimal(ordinal),
        _ => reader.GetInt64(ordinal),
    };
}
