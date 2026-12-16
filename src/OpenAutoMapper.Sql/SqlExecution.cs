#nullable enable

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;

namespace OpenAutoMapper.Sql;

/// <summary>
/// Provider-neutral execution helpers the generated methods call (row counts and other
/// dialect-specific helpers live in the provider packages). Readers are generated per result type, so there is
/// no reflection; each reader first checks the result shape (<see cref="SqlShape.Verify"/> or <see cref="SqlShape.ResolveOrdinals"/>).
/// </summary>
public static class SqlExecution
{
    /// <summary>The first row, or default when there is none (also the result of a compare-and-set
    /// <c>UPDATE … OUTPUT …</c> whose condition matched no row: a conflict, not an exception).</summary>
    public static async Task<T?> QueryFirstOrDefaultAsync<T>(DbCommand command, Func<DbDataReader, T> read, CancellationToken cancellationToken)
    {
        await using (command.ConfigureAwait(false))
        {
            await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, cancellationToken).ConfigureAwait(false);
            return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? read(reader) : default;
        }
    }

    /// <summary>ValueTask variant of <see cref="QueryFirstOrDefaultAsync{T}(DbCommand, Func{DbDataReader, T}, CancellationToken)"/>.</summary>
    public static async ValueTask<T?> QueryFirstOrDefaultValueTaskAsync<T>(DbCommand command, Func<DbDataReader, T> read, CancellationToken cancellationToken)
    {
        await using (command.ConfigureAwait(false))
        {
            await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, cancellationToken).ConfigureAwait(false);
            return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? read(reader) : default;
        }
    }

    /// <summary>All rows.</summary>
    public static async Task<IReadOnlyList<T>> QueryListAsync<T>(DbCommand command, Func<DbDataReader, T> read, CancellationToken cancellationToken)
    {
        await using (command.ConfigureAwait(false))
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return Array.Empty<T>();
            }

            var rows = new List<T> { read(reader) };
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add(read(reader));
            }

            return rows;
        }
    }

    /// <summary>ValueTask variant of <see cref="QueryListAsync{T}(DbCommand, Func{DbDataReader, T}, CancellationToken)"/>.</summary>
    public static async ValueTask<IReadOnlyList<T>> QueryListValueTaskAsync<T>(DbCommand command, Func<DbDataReader, T> read, CancellationToken cancellationToken)
    {
        await using (command.ConfigureAwait(false))
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return Array.Empty<T>();
            }

            var rows = new List<T> { read(reader) };
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add(read(reader));
            }

            return rows;
        }
    }

    /// <summary>
    /// The first row, or default when there is none, read by a generated reader with compile-time ordinals after
    /// verifying column count and names in order (<see cref="SqlShape.Verify"/>, zero allocation).
    /// </summary>
    public static async Task<T?> QueryFirstOrDefaultAsync<T>(DbCommand command, IReadOnlyList<string> expectedColumns, string query, Func<DbDataReader, T> read, CancellationToken cancellationToken)
    {
        await using (command.ConfigureAwait(false))
        {
            await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return default;
            }

            VerifyExpected(reader, expectedColumns, query);
            return read(reader);
        }
    }

    /// <summary>ValueTask variant of <see cref="QueryFirstOrDefaultAsync{T}(DbCommand, IReadOnlyList{string}, string, Func{DbDataReader, T}, CancellationToken)"/>.</summary>
    public static async ValueTask<T?> QueryFirstOrDefaultValueTaskAsync<T>(DbCommand command, IReadOnlyList<string> expectedColumns, string query, Func<DbDataReader, T> read, CancellationToken cancellationToken)
    {
        await using (command.ConfigureAwait(false))
        {
            await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return default;
            }

            VerifyExpected(reader, expectedColumns, query);
            return read(reader);
        }
    }

    /// <summary>
    /// All rows, read by a generated reader with compile-time ordinals after verifying column count and names once
    /// (<see cref="SqlShape.Verify"/>, zero ordinal-array allocation).
    /// </summary>
    public static async Task<IReadOnlyList<T>> QueryListAsync<T>(DbCommand command, IReadOnlyList<string> expectedColumns, string query, Func<DbDataReader, T> read, CancellationToken cancellationToken)
    {
        await using (command.ConfigureAwait(false))
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return Array.Empty<T>();
            }

            VerifyExpected(reader, expectedColumns, query);
            var rows = new List<T> { read(reader) };
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add(read(reader));
            }

            return rows;
        }
    }

    /// <summary>ValueTask variant of <see cref="QueryListAsync{T}(DbCommand, IReadOnlyList{string}, string, Func{DbDataReader, T}, CancellationToken)"/>.</summary>
    public static async ValueTask<IReadOnlyList<T>> QueryListValueTaskAsync<T>(DbCommand command, IReadOnlyList<string> expectedColumns, string query, Func<DbDataReader, T> read, CancellationToken cancellationToken)
    {
        await using (command.ConfigureAwait(false))
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return Array.Empty<T>();
            }

            VerifyExpected(reader, expectedColumns, query);
            var rows = new List<T> { read(reader) };
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add(read(reader));
            }

            return rows;
        }
    }

    /// <summary>
    /// The first row, or default when there is none, read by a generated reader that receives the
    /// positions of <paramref name="columns"/> (resolved once, see <see cref="SqlShape.ResolveOrdinals"/>).
    /// </summary>
    public static async Task<T?> QueryFirstOrDefaultAsync<T>(DbCommand command, IReadOnlyList<string> columns, string query, Func<DbDataReader, int[], T> read, CancellationToken cancellationToken)
    {
        await using (command.ConfigureAwait(false))
        {
            await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return default;
            }

            var ordinals = SqlShape.ResolveOrdinals(reader, columns, query);
            return read(reader, ordinals);
        }
    }

    /// <summary>ValueTask variant of <see cref="QueryFirstOrDefaultAsync{T}(DbCommand, IReadOnlyList{string}, string, Func{DbDataReader, int[], T}, CancellationToken)"/>.</summary>
    public static async ValueTask<T?> QueryFirstOrDefaultValueTaskAsync<T>(DbCommand command, IReadOnlyList<string> columns, string query, Func<DbDataReader, int[], T> read, CancellationToken cancellationToken)
    {
        await using (command.ConfigureAwait(false))
        {
            await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return default;
            }

            var ordinals = SqlShape.ResolveOrdinals(reader, columns, query);
            return read(reader, ordinals);
        }
    }

    /// <summary>All rows, read by a generated reader that receives the column positions (resolved once).</summary>
    public static async Task<IReadOnlyList<T>> QueryListAsync<T>(DbCommand command, IReadOnlyList<string> columns, string query, Func<DbDataReader, int[], T> read, CancellationToken cancellationToken)
    {
        await using (command.ConfigureAwait(false))
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return Array.Empty<T>();
            }

            var ordinals = SqlShape.ResolveOrdinals(reader, columns, query);
            var rows = new List<T> { read(reader, ordinals) };
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add(read(reader, ordinals));
            }

            return rows;
        }
    }

    /// <summary>ValueTask variant of <see cref="QueryListAsync{T}(DbCommand, IReadOnlyList{string}, string, Func{DbDataReader, int[], T}, CancellationToken)"/>.</summary>
    public static async ValueTask<IReadOnlyList<T>> QueryListValueTaskAsync<T>(DbCommand command, IReadOnlyList<string> columns, string query, Func<DbDataReader, int[], T> read, CancellationToken cancellationToken)
    {
        await using (command.ConfigureAwait(false))
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return Array.Empty<T>();
            }

            var ordinals = SqlShape.ResolveOrdinals(reader, columns, query);
            var rows = new List<T> { read(reader, ordinals) };
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add(read(reader, ordinals));
            }

            return rows;
        }
    }

    /// <summary>Runs the command for its effect only.</summary>
    public static async Task ExecuteAsync(DbCommand command, CancellationToken cancellationToken)
    {
        await using (command.ConfigureAwait(false))
        {
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>ValueTask variant of <see cref="ExecuteAsync"/>.</summary>
    public static async ValueTask ExecuteValueTaskAsync(DbCommand command, CancellationToken cancellationToken)
    {
        await using (command.ConfigureAwait(false))
        {
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Runs the command and returns the number of rows its statements changed.</summary>
    public static async Task<int> ExecuteNonQueryAsync(DbCommand command, CancellationToken cancellationToken)
    {
        await using (command.ConfigureAwait(false))
        {
            return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>ValueTask variant of <see cref="ExecuteNonQueryAsync"/>.</summary>
    public static async ValueTask<int> ExecuteNonQueryValueTaskAsync(DbCommand command, CancellationToken cancellationToken)
    {
        await using (command.ConfigureAwait(false))
        {
            return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The first column of the first row; default for no row or DBNull.</summary>
    public static async Task<T?> ScalarAsync<T>(DbCommand command, CancellationToken cancellationToken)
    {
        await using (command.ConfigureAwait(false))
        {
            var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            return value is null or DBNull ? default : (T)value;
        }
    }

    /// <summary>ValueTask variant of <see cref="ScalarAsync{T}"/>.</summary>
    public static async ValueTask<T?> ScalarValueTaskAsync<T>(DbCommand command, CancellationToken cancellationToken)
    {
        await using (command.ConfigureAwait(false))
        {
            var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            return value is null or DBNull ? default : (T)value;
        }
    }

    private static void VerifyExpected(DbDataReader reader, IReadOnlyList<string> expectedColumns, string query)
    {
        if (expectedColumns is string[] array)
        {
            if (array.Length > 0)
            {
                SqlShape.VerifyArray(reader, array, query);
            }
        }
        else if (expectedColumns.Count > 0)
        {
            SqlShape.Verify(reader, expectedColumns, query);
        }
    }
}
