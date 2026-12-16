#nullable enable

using System;
using System.Collections.Generic;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;

namespace OpenAutoMapper.Sql.Postgres;

/// <summary>
/// Npgsql-typed execution helpers called by generated PostgreSQL [Sql] methods: uses sealed
/// <see cref="NpgsqlDataReader"/> directly so column reads devirtualize and avoid base-class dispatch.
/// </summary>
public static class PostgresExecution
{
    /// <summary>The first row or scalar, or default when there is none.</summary>
    public static async Task<T?> QueryFirstOrDefaultAsync<T>(NpgsqlCommand command, Func<NpgsqlDataReader, T> read, CancellationToken cancellationToken)
    {
        await using (command.ConfigureAwait(false))
        {
            await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, cancellationToken).ConfigureAwait(false);
            return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? read(reader) : default;
        }
    }

    /// <summary>ValueTask variant of <see cref="QueryFirstOrDefaultAsync{T}(NpgsqlCommand, Func{NpgsqlDataReader, T}, CancellationToken)"/>.</summary>
    public static async ValueTask<T?> QueryFirstOrDefaultValueTaskAsync<T>(NpgsqlCommand command, Func<NpgsqlDataReader, T> read, CancellationToken cancellationToken)
    {
        await using (command.ConfigureAwait(false))
        {
            await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, cancellationToken).ConfigureAwait(false);
            return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? read(reader) : default;
        }
    }

    /// <summary>All rows, without shape verification (scalars).</summary>
    public static async Task<IReadOnlyList<T>> QueryListAsync<T>(NpgsqlCommand command, Func<NpgsqlDataReader, T> read, CancellationToken cancellationToken)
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

    /// <summary>ValueTask variant of <see cref="QueryListAsync{T}(NpgsqlCommand, Func{NpgsqlDataReader, T}, CancellationToken)"/>.</summary>
    public static async ValueTask<IReadOnlyList<T>> QueryListValueTaskAsync<T>(NpgsqlCommand command, Func<NpgsqlDataReader, T> read, CancellationToken cancellationToken)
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

    /// <summary>The first row, read with compile-time ordinals after optional column-name verification.</summary>
    public static async Task<T?> QueryFirstOrDefaultAsync<T>(NpgsqlCommand command, string[] expectedColumns, string query, Func<NpgsqlDataReader, T> read, CancellationToken cancellationToken)
    {
        await using (command.ConfigureAwait(false))
        {
            await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return default;
            }

            if (expectedColumns.Length > 0)
            {
                Verify(reader, expectedColumns, query);
            }

            return read(reader);
        }
    }

    /// <summary>ValueTask variant of <see cref="QueryFirstOrDefaultAsync{T}(NpgsqlCommand, string[], string, Func{NpgsqlDataReader, T}, CancellationToken)"/>.</summary>
    public static async ValueTask<T?> QueryFirstOrDefaultValueTaskAsync<T>(NpgsqlCommand command, string[] expectedColumns, string query, Func<NpgsqlDataReader, T> read, CancellationToken cancellationToken)
    {
        await using (command.ConfigureAwait(false))
        {
            await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return default;
            }

            if (expectedColumns.Length > 0)
            {
                Verify(reader, expectedColumns, query);
            }

            return read(reader);
        }
    }

    /// <summary>All rows, read with compile-time ordinals after optional column-name verification.</summary>
    public static async Task<IReadOnlyList<T>> QueryListAsync<T>(NpgsqlCommand command, string[] expectedColumns, string query, Func<NpgsqlDataReader, T> read, CancellationToken cancellationToken)
    {
        await using (command.ConfigureAwait(false))
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return Array.Empty<T>();
            }

            if (expectedColumns.Length > 0)
            {
                Verify(reader, expectedColumns, query);
            }

            var rows = new List<T> { read(reader) };
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add(read(reader));
            }

            return rows;
        }
    }

    /// <summary>ValueTask variant of <see cref="QueryListAsync{T}(NpgsqlCommand, string[], string, Func{NpgsqlDataReader, T}, CancellationToken)"/>.</summary>
    public static async ValueTask<IReadOnlyList<T>> QueryListValueTaskAsync<T>(NpgsqlCommand command, string[] expectedColumns, string query, Func<NpgsqlDataReader, T> read, CancellationToken cancellationToken)
    {
        await using (command.ConfigureAwait(false))
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return Array.Empty<T>();
            }

            if (expectedColumns.Length > 0)
            {
                Verify(reader, expectedColumns, query);
            }

            var rows = new List<T> { read(reader) };
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add(read(reader));
            }

            return rows;
        }
    }

    /// <summary>The first row, read by name-resolved ordinals (undescribed query).</summary>
    public static async Task<T?> QueryFirstOrDefaultAsync<T>(NpgsqlCommand command, string[] columns, string query, Func<NpgsqlDataReader, int[], T> read, CancellationToken cancellationToken)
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

    /// <summary>ValueTask variant of <see cref="QueryFirstOrDefaultAsync{T}(NpgsqlCommand, string[], string, Func{NpgsqlDataReader, int[], T}, CancellationToken)"/>.</summary>
    public static async ValueTask<T?> QueryFirstOrDefaultValueTaskAsync<T>(NpgsqlCommand command, string[] columns, string query, Func<NpgsqlDataReader, int[], T> read, CancellationToken cancellationToken)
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

    /// <summary>All rows, read by name-resolved ordinals (undescribed query).</summary>
    public static async Task<IReadOnlyList<T>> QueryListAsync<T>(NpgsqlCommand command, string[] columns, string query, Func<NpgsqlDataReader, int[], T> read, CancellationToken cancellationToken)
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

    /// <summary>ValueTask variant of <see cref="QueryListAsync{T}(NpgsqlCommand, string[], string, Func{NpgsqlDataReader, int[], T}, CancellationToken)"/>.</summary>
    public static async ValueTask<IReadOnlyList<T>> QueryListValueTaskAsync<T>(NpgsqlCommand command, string[] columns, string query, Func<NpgsqlDataReader, int[], T> read, CancellationToken cancellationToken)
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
    public static async Task ExecuteAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        await using (command.ConfigureAwait(false))
        {
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>ValueTask variant of <see cref="ExecuteAsync"/>.</summary>
    public static async ValueTask ExecuteValueTaskAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        await using (command.ConfigureAwait(false))
        {
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Runs the command and returns the number of rows its statements changed.</summary>
    public static async Task<int> ExecuteNonQueryAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        await using (command.ConfigureAwait(false))
        {
            return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>ValueTask variant of <see cref="ExecuteNonQueryAsync"/>.</summary>
    public static async ValueTask<int> ExecuteNonQueryValueTaskAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        await using (command.ConfigureAwait(false))
        {
            return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static void Verify(NpgsqlDataReader reader, string[] expectedColumns, string query)
    {
        if (reader.FieldCount != expectedColumns.Length)
        {
            throw new ShapeMismatchException(query, expectedColumns.Length, reader.FieldCount, null, null);
        }

        for (var i = 0; i < expectedColumns.Length; i++)
        {
            var actual = reader.GetName(i);
            if (!string.Equals(actual, expectedColumns[i], StringComparison.OrdinalIgnoreCase))
            {
                throw new ShapeMismatchException(query, expectedColumns.Length, reader.FieldCount, expectedColumns[i], actual);
            }
        }
    }
}
