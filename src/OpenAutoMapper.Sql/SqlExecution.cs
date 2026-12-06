#nullable enable

using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;

namespace OpenAutoMapper.Sql;

/// <summary>
/// Provider-neutral execution helpers the generated methods call (row counts and other
/// dialect-specific helpers live in the provider packages). Readers are generated per result type, so there is
/// no reflection; each reader first checks the result shape (<see cref="SqlShape.Verify"/>).
/// </summary>
public static class SqlExecution
{
    /// <summary>The first row, or default when there is none (also the result of a compare-and-set
    /// <c>UPDATE … OUTPUT …</c> whose condition matched no row: a conflict, not an exception).</summary>
    public static async Task<T?> QueryFirstOrDefaultAsync<T>(DbCommand command, Func<DbDataReader, T> read, CancellationToken cancellationToken)
    {
        using (command)
        {
            using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? read(reader) : default;
        }
    }

    /// <summary>All rows.</summary>
    public static async Task<IReadOnlyList<T>> QueryListAsync<T>(DbCommand command, Func<DbDataReader, T> read, CancellationToken cancellationToken)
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
    public static async Task<T?> ScalarAsync<T>(DbCommand command, CancellationToken cancellationToken)
    {
        using (command)
        {
            var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            return value is null or DBNull ? default : (T)value;
        }
    }
}
