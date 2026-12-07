#nullable enable

using System;
using System.Collections;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using Microsoft.Data.SqlClient.Server;

namespace OpenAutoMapper.Sql.SqlServer;

/// <summary>
/// Rows for single-column table-valued parameters, the safe way to pass a list (<c>WHERE Id IN
/// (SELECT Value FROM @ids)</c>): one parameter regardless of list length, no 2,100-parameter limit
/// and one cached plan. The column is named "Value" unless given.
/// </summary>
public static class SqlServerTvp
{
    internal static SqlMetaData DefaultIntMeta { get; } = new("Value", SqlDbType.Int);
    internal static SqlMetaData DefaultBigIntMeta { get; } = new("Value", SqlDbType.BigInt);
    internal static SqlMetaData DefaultGuidMeta { get; } = new("Value", SqlDbType.UniqueIdentifier);

    public static IEnumerable<SqlDataRecord> Ints(IEnumerable<int> values, string column = "Value") =>
        Rows(values, column == "Value" ? DefaultIntMeta : new SqlMetaData(column, SqlDbType.Int), static (r, v) => r.SetInt32(0, v));

    public static IEnumerable<SqlDataRecord> BigInts(IEnumerable<long> values, string column = "Value") =>
        Rows(values, column == "Value" ? DefaultBigIntMeta : new SqlMetaData(column, SqlDbType.BigInt), static (r, v) => r.SetInt64(0, v));

    public static IEnumerable<SqlDataRecord> Guids(IEnumerable<Guid> values, string column = "Value") =>
        Rows(values, column == "Value" ? DefaultGuidMeta : new SqlMetaData(column, SqlDbType.UniqueIdentifier), static (r, v) => r.SetGuid(0, v));

    public static IEnumerable<SqlDataRecord> VarChars(IEnumerable<string> values, int size, string column = "Value") =>
        Rows(values, new SqlMetaData(column, SqlDbType.VarChar, size), static (r, v) => r.SetString(0, v));

    public static IEnumerable<SqlDataRecord> NVarChars(IEnumerable<string> values, int size, string column = "Value") =>
        Rows(values, new SqlMetaData(column, SqlDbType.NVarChar, size), static (r, v) => r.SetString(0, v));

    /// <summary>
    /// Streams <paramref name="values"/> as a single reused <see cref="SqlDataRecord"/> (O(1) memory, zero list
    /// materialization) for SqlClient TVP serialization. Returns null when <paramref name="values"/> is empty.
    /// </summary>
    internal static IEnumerable<SqlDataRecord>? StreamNonEmpty<T>(IEnumerable<T>? values, SqlMetaData column, Action<SqlDataRecord, T> set)
    {
        if (values is null)
        {
            return null;
        }

        if (values.TryGetNonEnumeratedCount(out var count))
        {
            return count == 0 ? null : new StreamingRecords<T>(values, column, set);
        }

        var enumerator = values.GetEnumerator();
        if (!enumerator.MoveNext())
        {
            enumerator.Dispose();
            return null;
        }

        return new PrimedStreamingRecords<T>(enumerator.Current, enumerator, column, set);
    }

    private static List<SqlDataRecord> Rows<T>(IEnumerable<T> values, SqlMetaData column, Action<SqlDataRecord, T> set)
    {
        ArgumentNullException.ThrowIfNull(values);

        var rows = values.TryGetNonEnumeratedCount(out var count)
            ? new List<SqlDataRecord>(count)
            : new List<SqlDataRecord>();
        foreach (var value in values)
        {
            var record = new SqlDataRecord(column);
            set(record, value);
            rows.Add(record);
        }

        return rows;
    }

    private sealed class StreamingRecords<T>(IEnumerable<T> values, SqlMetaData column, Action<SqlDataRecord, T> set) : IEnumerable<SqlDataRecord>
    {
        public IEnumerator<SqlDataRecord> GetEnumerator()
        {
            var record = new SqlDataRecord(column);
            foreach (var value in values)
            {
                set(record, value);
                yield return record;
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class PrimedStreamingRecords<T>(T first, IEnumerator<T> rest, SqlMetaData column, Action<SqlDataRecord, T> set) : IEnumerable<SqlDataRecord>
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
                var record = new SqlDataRecord(column);
                set(record, first);
                yield return record;
                while (rest.MoveNext())
                {
                    set(record, rest.Current);
                    yield return record;
                }
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
