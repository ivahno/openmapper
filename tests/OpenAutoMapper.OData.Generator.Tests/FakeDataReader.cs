using System.Collections;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;

namespace OpenAutoMapper.OData.Testing;

/// <summary>
/// One row of values for the generated writers and readers (null is a database NULL). Typed getters cast strictly, as
/// SqlClient does; the field type comes from the value. Trim-safe, so the Native AOT probe uses it too.
/// </summary>
internal sealed class FakeDataReader(params object?[] row) : DbDataReader
{
    public override int FieldCount => row.Length;

    public override object this[int ordinal] => GetValue(ordinal);

    public override object this[string name] => throw new NotSupportedException();

    public override int Depth => 0;

    public override bool HasRows => true;

    public override bool IsClosed => false;

    public override int RecordsAffected => -1;

    public override bool IsDBNull(int ordinal) => row[ordinal] is null;

    public override object GetValue(int ordinal) => row[ordinal] ?? DBNull.Value;

    public override bool GetBoolean(int ordinal) => (bool)GetValue(ordinal);

    public override byte GetByte(int ordinal) => (byte)GetValue(ordinal);

    public override short GetInt16(int ordinal) => (short)GetValue(ordinal);

    public override int GetInt32(int ordinal) => (int)GetValue(ordinal);

    public override long GetInt64(int ordinal) => (long)GetValue(ordinal);

    public override float GetFloat(int ordinal) => (float)GetValue(ordinal);

    public override double GetDouble(int ordinal) => (double)GetValue(ordinal);

    public override decimal GetDecimal(int ordinal) => (decimal)GetValue(ordinal);

    public override string GetString(int ordinal) => (string)GetValue(ordinal);

    public override Guid GetGuid(int ordinal) => (Guid)GetValue(ordinal);

    public override DateTime GetDateTime(int ordinal) => (DateTime)GetValue(ordinal);

    public override char GetChar(int ordinal) => (char)GetValue(ordinal);

    [return: DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicProperties)]
    public override Type GetFieldType(int ordinal) => row[ordinal] switch
    {
        string => typeof(string),
        bool => typeof(bool),
        byte => typeof(byte),
        short => typeof(short),
        int => typeof(int),
        long => typeof(long),
        float => typeof(float),
        double => typeof(double),
        decimal => typeof(decimal),
        Guid => typeof(Guid),
        DateTime => typeof(DateTime),
        DateTimeOffset => typeof(DateTimeOffset),
        DateOnly => typeof(DateOnly),
        TimeOnly => typeof(TimeOnly),
        _ => typeof(object),
    };

    public override string GetDataTypeName(int ordinal) => GetFieldType(ordinal).Name;

    public override string GetName(int ordinal) => "c" + ordinal;

    public override int GetOrdinal(string name) => int.Parse(name.AsSpan(1), provider: null);

    public override int GetValues(object[] values) => throw new NotSupportedException();

    public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();

    public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();

    public override IEnumerator GetEnumerator() => throw new NotSupportedException();

    public override bool NextResult() => false;

    public override bool Read() => true;
}
