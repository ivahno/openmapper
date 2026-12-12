#nullable enable

using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.Server;

namespace OpenAutoMapper.Sql.SqlServer;

/// <summary>
/// Typed parameter factories. Every parameter carries the exact SQL type of the column it is
/// compared with: inferred types (nvarchar for strings, datetime for DateTime) make SQL Server
/// convert indexed varchar columns (scans) and round datetime2 values. Nulls become DBNull.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1720:Identifier contains type name",
    Justification = "Factory names mirror SqlDbType members (Int, Char, Decimal, ...) on purpose.")]
public static class SqlServerParameters
{
    public static SqlParameter VarChar(string name, string? value, int size) => Create(name, SqlDbType.VarChar, value, size);

    public static SqlParameter NVarChar(string name, string? value, int size) => Create(name, SqlDbType.NVarChar, value, size);

    public static SqlParameter Char(string name, string? value, int size) => Create(name, SqlDbType.Char, value, size);

    public static SqlParameter NChar(string name, string? value, int size) => Create(name, SqlDbType.NChar, value, size);

    public static SqlParameter Int(string name, int? value) => Create(name, SqlDbType.Int, value);

    public static SqlParameter BigInt(string name, long? value) => Create(name, SqlDbType.BigInt, value);

    public static SqlParameter SmallInt(string name, short? value) => Create(name, SqlDbType.SmallInt, value);

    public static SqlParameter TinyInt(string name, byte? value) => Create(name, SqlDbType.TinyInt, value);

    public static SqlParameter Bit(string name, bool? value) => Create(name, SqlDbType.Bit, value);

    public static SqlParameter Decimal(string name, decimal? value, byte precision, byte scale)
    {
        var parameter = Create(name, SqlDbType.Decimal, value);
        parameter.Precision = precision;
        parameter.Scale = scale;
        return parameter;
    }

    public static SqlParameter UniqueIdentifier(string name, Guid? value) => Create(name, SqlDbType.UniqueIdentifier, value);

    public static SqlParameter DateTime(string name, System.DateTime? value) => Create(name, SqlDbType.DateTime, value);

    public static SqlParameter SmallDateTime(string name, System.DateTime? value) => Create(name, SqlDbType.SmallDateTime, value);

    public static SqlParameter DateTime2(string name, System.DateTime? value, byte scale = 7)
    {
        var parameter = Create(name, SqlDbType.DateTime2, value);
        parameter.Scale = scale;
        return parameter;
    }

    public static SqlParameter Date(string name, System.DateTime? value) => Create(name, SqlDbType.Date, value);

    public static SqlParameter Date(string name, DateOnly? value) => Create(name, SqlDbType.Date, value);

    public static SqlParameter DateTimeOffset(string name, System.DateTimeOffset? value, byte scale = 7)
    {
        var parameter = Create(name, SqlDbType.DateTimeOffset, value);
        parameter.Scale = scale;
        return parameter;
    }

    public static SqlParameter VarBinary(string name, byte[]? value, int size) => Create(name, SqlDbType.VarBinary, value, size);

    /// <summary>A rowversion value (binary(8)), e.g. for <c>WHERE RV = @rv</c> compare-and-set.</summary>
    public static SqlParameter RowVersion(string name, byte[]? value) => Create(name, SqlDbType.Timestamp, value);

    /// <summary>A table-valued parameter of the given user-defined table type (see <see cref="SqlServerTvp"/>).</summary>
    public static SqlParameter Structured(string name, string typeName, IEnumerable<SqlDataRecord>? rows)
    {
        // An empty sequence must be passed as null: SqlClient rejects TVPs with no rows.
        IEnumerable<SqlDataRecord>? value = rows is null ? null : NullIfEmpty(rows);
        return new SqlParameter(name, SqlDbType.Structured) { TypeName = typeName, Value = value };
    }

    /// <summary>A list sent as one JSON array (1.3.2 S5), for <c>OPENJSON(@name) WITH (…)</c>: <c>nvarchar(max)</c>.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static SqlParameter Json(string name, string json) =>
        new(name, SqlDbType.NVarChar, -1) { Value = json };

    /// <summary>Streaming TVP for generated methods: sends int values with O(1) memory (reuses one SqlDataRecord).</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static SqlParameter StructuredInts(string name, string typeName, IEnumerable<int>? values) =>
        new(name, SqlDbType.Structured)
        {
            TypeName = typeName,
            Value = SqlServerTvp.StreamNonEmpty(values, SqlServerTvp.DefaultIntMeta, static (r, v) => r.SetInt32(0, v)),
        };

    /// <summary>Streaming TVP for generated methods: sends long values with O(1) memory (reuses one SqlDataRecord).</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static SqlParameter StructuredBigInts(string name, string typeName, IEnumerable<long>? values) =>
        new(name, SqlDbType.Structured)
        {
            TypeName = typeName,
            Value = SqlServerTvp.StreamNonEmpty(values, SqlServerTvp.DefaultBigIntMeta, static (r, v) => r.SetInt64(0, v)),
        };

    /// <summary>Streaming TVP for generated methods: sends Guid values with O(1) memory (reuses one SqlDataRecord).</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static SqlParameter StructuredGuids(string name, string typeName, IEnumerable<Guid>? values) =>
        new(name, SqlDbType.Structured)
        {
            TypeName = typeName,
            Value = SqlServerTvp.StreamNonEmpty(values, SqlServerTvp.DefaultGuidMeta, static (r, v) => r.SetGuid(0, v)),
        };

    /// <summary>
    /// The size to give a string parameter declared as <paramref name="size"/>. SqlClient silently
    /// truncates a longer value, so that a 25-character value would match a varchar(20) key on its first
    /// 20 characters; a longer value gets <paramref name="widened"/> instead (-1 for max), so it fails to
    /// match or fails to insert. Only over-long values pay the extra plan.
    /// </summary>
    public static int SizeFor(string? value, int size, int widened) => value is not null && value.Length > size ? widened : size;

    /// <summary>The binary counterpart of <see cref="SizeFor(string?, int, int)"/>.</summary>
    public static int SizeFor(byte[]? value, int size, int widened) => value is not null && value.Length > size ? widened : size;

    /// <summary>
    /// A parameter typed from a SQL Server type name ("varchar(20)", "decimal(9,2)", "datetime2(3)"),
    /// for SQL built at runtime from metadata. Generated code calls the typed factories directly.
    /// </summary>
    public static SqlParameter FromStoreType(string name, string storeType, object? value)
    {
        var type = SqlServerStoreType.Parse(storeType);
        var parameter = Create(name, type.Type, value, type.Size);
        if (type.Type == SqlDbType.Decimal)
        {
            parameter.Precision = type.Precision;
            parameter.Scale = type.Scale;
        }
        else if (type.Type is SqlDbType.DateTime2 or SqlDbType.DateTimeOffset or SqlDbType.Time)
        {
            parameter.Scale = type.Scale;
        }

        return parameter;
    }

    private static SqlParameter Create(string name, SqlDbType type, object? value, int size = 0)
    {
        var parameter = new SqlParameter(name, type) { Value = value ?? DBNull.Value };
        if (size > 0)
        {
            var widened = type switch
            {
                SqlDbType.Char or SqlDbType.Binary => 8000,
                SqlDbType.NChar => 4000,
                _ => -1,
            };
            parameter.Size = value switch
            {
                string text => SizeFor(text, size, widened),
                byte[] bytes => SizeFor(bytes, size, widened),
                _ => size,
            };
        }
        else if (size != 0)
        {
            parameter.Size = size;
        }

        return parameter;
    }

    private static IEnumerable<SqlDataRecord>? NullIfEmpty(IEnumerable<SqlDataRecord> rows)
    {
        if (rows is ICollection<SqlDataRecord> collection)
        {
            return collection.Count == 0 ? null : rows;
        }

        if (rows is IReadOnlyCollection<SqlDataRecord> readOnly)
        {
            return readOnly.Count == 0 ? null : rows;
        }

        var enumerator = rows.GetEnumerator();
        if (!enumerator.MoveNext())
        {
            enumerator.Dispose();
            return null;
        }

        return new PrimedRecordSequence(enumerator.Current, enumerator);
    }

    private sealed class PrimedRecordSequence(SqlDataRecord first, IEnumerator<SqlDataRecord> rest) : IEnumerable<SqlDataRecord>
    {
        private bool _consumed;

        public IEnumerator<SqlDataRecord> GetEnumerator()
        {
            if (_consumed)
            {
                throw new InvalidOperationException("A streamed TVP sequence can be enumerated only once.");
            }

            _consumed = true;
            return Iterate();
        }

        private IEnumerator<SqlDataRecord> Iterate()
        {
            using (rest)
            {
                yield return first;
                while (rest.MoveNext())
                {
                    yield return rest.Current;
                }
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
