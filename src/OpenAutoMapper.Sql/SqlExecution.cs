#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;

namespace OpenAutoMapper.Sql;

/// <summary>
/// Execution helpers the generated methods call. Readers are generated per result type, so there is
/// no reflection; each reader first checks the result shape (<see cref="SqlShape.Verify"/>).
/// </summary>
public static class SqlExecution
{
    /// <summary>The first row, or default when there is none (also the result of a compare-and-set
    /// <c>UPDATE … OUTPUT …</c> whose condition matched no row: a conflict, not an exception).</summary>
    public static async Task<T?> QueryFirstOrDefaultAsync<T>(SqlCommand command, Func<SqlDataReader, T> read, CancellationToken cancellationToken)
    {
        using (command)
        {
            using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? read(reader) : default;
        }
    }

    /// <summary>All rows.</summary>
    public static async Task<IReadOnlyList<T>> QueryListAsync<T>(SqlCommand command, Func<SqlDataReader, T> read, CancellationToken cancellationToken)
    {
        using (command)
        {
            using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            var rows = new List<T>();
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add(read(reader));
            }

            return rows;
        }
    }

    /// <summary>The first column of the first row; default for no row or DBNull.</summary>
    public static async Task<T?> ScalarAsync<T>(SqlCommand command, CancellationToken cancellationToken)
    {
        using (command)
        {
            var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            return value is null or DBNull ? default : (T)value;
        }
    }

    /// <summary>
    /// Rows affected by the last statement, read with <c>SELECT @@ROWCOUNT</c> after it. Unlike
    /// <c>ExecuteNonQuery</c>'s return value, this works under <c>SET NOCOUNT ON</c> (which makes it -1).
    /// </summary>
    public static async Task<int> RowCountAsync(SqlCommand command, CancellationToken cancellationToken)
    {
        command.CommandText += "\nSELECT @@ROWCOUNT;";
        var count = await ScalarAsync<int>(command, cancellationToken).ConfigureAwait(false);
        return count;
    }
}
