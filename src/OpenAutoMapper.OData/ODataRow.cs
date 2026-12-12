using System.Data.Common;
using OpenAutoMapper.Sql.Composition;

namespace OpenAutoMapper.OData;

/// <summary>
/// The current row of <see cref="ODataQuery{T}.ReadRowsAsync"/>: the selected members' values, read from the database
/// reader by each member's type (no reflection). A view, not a copy: it is valid until the next row is read; copy what
/// must outlive it. Columns are numbered from 0 in <see cref="ODataQuery{T}.Columns"/> order.
/// </summary>
public sealed class ODataRow
{
    private readonly DbDataReader _reader;
    private readonly ODataMember[] _columns;
    private readonly int[] _ordinals;

    internal ODataRow(DbDataReader reader, ODataMember[] columns, int[] ordinals)
    {
        _reader = reader;
        _columns = columns;
        _ordinals = ordinals;
    }

    /// <summary>The number of columns.</summary>
    public int FieldCount => _columns.Length;

    /// <summary>The column's OData name (as in the service's payloads).</summary>
    public string GetName(int ordinal) => _columns[ordinal].Name;

    /// <summary>
    /// The zero-based ordinal of the column named <paramref name="name"/> (exact match, else an unambiguous
    /// case-insensitive match).
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is null.</exception>
    /// <exception cref="ArgumentException">No selected column has that name (or two match ignoring case).</exception>
    public int GetOrdinal(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var match = -1;
        for (var i = 0; i < _columns.Length; i++)
        {
            if (string.Equals(_columns[i].Name, name, StringComparison.Ordinal))
            {
                return i;
            }

            if (string.Equals(_columns[i].Name, name, StringComparison.OrdinalIgnoreCase))
            {
                match = match == -1 ? i : -2;
            }
        }

        if (match >= 0)
        {
            return match;
        }

        throw new ArgumentException(match == -2
            ? $"Column '{name}' is ambiguous ignoring case."
            : $"Column '{name}' is not in this row.", nameof(name));
    }

    /// <summary>
    /// The CLR type <see cref="GetValue"/> returns for the column: the member's type without nullability, and
    /// <see cref="long"/> for an enum (its stored number).
    /// </summary>
    public Type GetFieldType(int ordinal)
    {
        var member = _columns[ordinal];
        return member.Enum is not null ? typeof(long) : member.Kind switch
        {
            ValueKind.Boolean => typeof(bool),
            ValueKind.Byte => typeof(byte),
            ValueKind.Int16 => typeof(short),
            ValueKind.Int32 => typeof(int),
            ValueKind.Int64 => typeof(long),
            ValueKind.Single => typeof(float),
            ValueKind.Double => typeof(double),
            ValueKind.Decimal => typeof(decimal),
            ValueKind.String => typeof(string),
            ValueKind.Guid => typeof(Guid),
            ValueKind.DateTime => typeof(DateTime),
            ValueKind.DateTimeOffset => typeof(DateTimeOffset),
            ValueKind.DateOnly => typeof(DateOnly),
            _ => typeof(TimeOnly),
        };
    }

    /// <summary>Whether the column is null in this row.</summary>
    public bool IsNull(int ordinal) => _reader.IsDBNull(_ordinals[ordinal]);

    /// <summary>
    /// The column's value as stored, or null: a DateTime as the database returns it (not moved to the service's time
    /// zone), an enum as its number (<see cref="long"/>; <see cref="GetString"/> gives its member names).
    /// </summary>
    public object? GetValue(int ordinal)
    {
        if (IsNull(ordinal))
        {
            return null;
        }

        return Read(_reader, _ordinals[ordinal], _columns[ordinal]);
    }

    /// <summary>A non-null member value by its kind (an enum as its number): no reflection.</summary>
    internal static object Read(DbDataReader reader, int i, ODataMember member) => member.Enum is not null ? GeneratedCodeSupport.ReadEnum(reader, i) : member.Kind switch
    {
        ValueKind.Boolean => reader.GetBoolean(i),
        ValueKind.Byte => reader.GetByte(i),
        ValueKind.Int16 => reader.GetInt16(i),
        ValueKind.Int32 => reader.GetInt32(i),
        ValueKind.Int64 => reader.GetInt64(i),
        ValueKind.Single => reader.GetFloat(i),
        ValueKind.Double => reader.GetDouble(i),
        ValueKind.Decimal => reader.GetDecimal(i),
        ValueKind.String => reader.GetString(i),
        ValueKind.Guid => reader.GetGuid(i),
        ValueKind.DateTime => reader.GetDateTime(i),
        ValueKind.DateTimeOffset => reader.GetFieldValue<DateTimeOffset>(i),
        ValueKind.DateOnly => reader.GetFieldValue<DateOnly>(i),
        _ => reader.GetFieldValue<TimeOnly>(i),
    };

    /// <summary>
    /// A string member's value, or an enum member's as the service writes it (a member name, flag names joined by commas,
    /// else the number); null when the column is null.
    /// </summary>
    /// <exception cref="InvalidCastException">The member is neither a string nor an enum.</exception>
    public string? GetString(int ordinal)
    {
        var member = _columns[ordinal];
        if (member.Enum is null && member.Kind != ValueKind.String)
        {
            throw WrongType(ordinal, "GetString");
        }

        if (IsNull(ordinal))
        {
            return null;
        }

        var i = _ordinals[ordinal];
        return member.Enum is { } type ? type.Format(GeneratedCodeSupport.ReadEnum(_reader, i)) : _reader.GetString(i);
    }

    public bool GetBoolean(int ordinal) => _reader.GetBoolean(Ordinal(ordinal, ValueKind.Boolean));

    public byte GetByte(int ordinal) => _reader.GetByte(Ordinal(ordinal, ValueKind.Byte));

    public short GetInt16(int ordinal) => _reader.GetInt16(Ordinal(ordinal, ValueKind.Int16));

    public int GetInt32(int ordinal) => _reader.GetInt32(Ordinal(ordinal, ValueKind.Int32));

    /// <summary>A long member's value, or an enum member's number.</summary>
    public long GetInt64(int ordinal) => _columns[ordinal].Enum is not null
        ? GeneratedCodeSupport.ReadEnum(_reader, NotNull(ordinal))
        : _reader.GetInt64(Ordinal(ordinal, ValueKind.Int64));

    public float GetFloat(int ordinal) => _reader.GetFloat(Ordinal(ordinal, ValueKind.Single));

    public double GetDouble(int ordinal) => _reader.GetDouble(Ordinal(ordinal, ValueKind.Double));

    public decimal GetDecimal(int ordinal) => _reader.GetDecimal(Ordinal(ordinal, ValueKind.Decimal));

    public Guid GetGuid(int ordinal) => _reader.GetGuid(Ordinal(ordinal, ValueKind.Guid));

    /// <summary>A DateTime member's value as stored (not moved to the service's time zone).</summary>
    public DateTime GetDateTime(int ordinal) => _reader.GetDateTime(Ordinal(ordinal, ValueKind.DateTime));

    public DateTimeOffset GetDateTimeOffset(int ordinal) => _reader.GetFieldValue<DateTimeOffset>(Ordinal(ordinal, ValueKind.DateTimeOffset));

    public DateOnly GetDateOnly(int ordinal) => _reader.GetFieldValue<DateOnly>(Ordinal(ordinal, ValueKind.DateOnly));

    public TimeOnly GetTimeOnly(int ordinal) => _reader.GetFieldValue<TimeOnly>(Ordinal(ordinal, ValueKind.TimeOnly));

    /// <summary>The reader ordinal of a non-null column of the given kind (the typed getters read only their own type).</summary>
    private int Ordinal(int ordinal, ValueKind kind, [System.Runtime.CompilerServices.CallerMemberName] string getter = "")
    {
        var member = _columns[ordinal];
        if (member.Kind != kind || member.Enum is not null)
        {
            throw WrongType(ordinal, getter);
        }

        return NotNull(ordinal);
    }

    private int NotNull(int ordinal) => IsNull(ordinal)
        ? throw new InvalidOperationException($"Column {ordinal} ('{_columns[ordinal].Name}') is null in this row; check IsNull, or use GetValue.")
        : _ordinals[ordinal];

    private InvalidCastException WrongType(int ordinal, string getter) =>
        new($"Column {ordinal} ('{_columns[ordinal].Name}') is {_columns[ordinal].EdmType}; {getter} doesn't read it (GetValue reads any column).");
}
