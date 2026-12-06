#nullable enable

using System;
using System.Collections.Generic;
using System.Data;
using Microsoft.Data.SqlClient.Server;

namespace OpenAutoMapper.Sql.SqlServer;

/// <summary>
/// Rows for single-column table-valued parameters, the safe way to pass a list (<c>WHERE Id IN
/// (SELECT Value FROM @ids)</c>): one parameter regardless of list length, no 2,100-parameter limit
/// and one cached plan. The column is named "Value" unless given.
/// </summary>
public static class SqlServerTvp
{
    public static IEnumerable<SqlDataRecord> Ints(IEnumerable<int> values, string column = "Value") =>
        Rows(values, new SqlMetaData(column, SqlDbType.Int), static (r, v) => r.SetInt32(0, v));

    public static IEnumerable<SqlDataRecord> BigInts(IEnumerable<long> values, string column = "Value") =>
        Rows(values, new SqlMetaData(column, SqlDbType.BigInt), static (r, v) => r.SetInt64(0, v));

    public static IEnumerable<SqlDataRecord> Guids(IEnumerable<Guid> values, string column = "Value") =>
        Rows(values, new SqlMetaData(column, SqlDbType.UniqueIdentifier), static (r, v) => r.SetGuid(0, v));

    public static IEnumerable<SqlDataRecord> VarChars(IEnumerable<string> values, int size, string column = "Value") =>
        Rows(values, new SqlMetaData(column, SqlDbType.VarChar, size), static (r, v) => r.SetString(0, v));

    public static IEnumerable<SqlDataRecord> NVarChars(IEnumerable<string> values, int size, string column = "Value") =>
        Rows(values, new SqlMetaData(column, SqlDbType.NVarChar, size), static (r, v) => r.SetString(0, v));

    private static List<SqlDataRecord> Rows<T>(IEnumerable<T> values, SqlMetaData column, Action<SqlDataRecord, T> set)
    {
        ArgumentNullException.ThrowIfNull(values);

        var rows = new List<SqlDataRecord>();
        foreach (var value in values)
        {
            var record = new SqlDataRecord(column);
            set(record, value);
            rows.Add(record);
        }

        return rows;
    }
}
