#nullable enable

using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;
using Npgsql.Schema;
using NpgsqlTypes;
using OpenAutoMapper.Sql.Schema;

namespace OpenAutoMapper.Sql.Postgres;

/// <summary>
/// Describes queries the way <c>oam sql prepare</c>, <c>oam sql verify</c> and the schema checks need (ADR 0003): the
/// statement is parsed and described by PostgreSQL without running (<see cref="CommandBehavior.SchemaOnly"/>), with
/// each parameter typed as the generated code sends it. A result column is NOT NULL when it comes straight from a
/// NOT NULL table column in a statement without an outer join or grouping sets, nullable when it comes from a
/// nullable table column, and unknown otherwise (expressions, views).
/// </summary>
public sealed class PostgresSchemaDescriber : ISqlSchemaDescriber
{
    private const string TypeNamesSql = "select t.oid, format_type(t.oid, null) from pg_catalog.pg_type t where t.oid = any(@oids)";

    private const string ColumnFactsSql =
        "select k.rel, k.num, a.attnotnull, c.relkind::text from unnest(@rels, @nums) as k(rel, num) " +
        "join pg_catalog.pg_attribute a on a.attrelid = k.rel and a.attnum = k.num " +
        "join pg_catalog.pg_class c on c.oid = k.rel";

    private const string TableSql =
        "select a.attnum, a.attname, format_type(a.atttypid, a.atttypmod), not a.attnotnull " +
        "from pg_catalog.pg_attribute a join pg_catalog.pg_class c on c.oid = a.attrelid " +
        "join pg_catalog.pg_namespace n on n.oid = c.relnamespace " +
        "where n.nspname = @schema and c.relname = @table and a.attnum > 0 and not a.attisdropped order by a.attnum";

    private readonly PostgresSession _session;

    // Type names and column facts don't change while one describer works through a project's queries: each is asked
    // of the catalog once (half the round trips of oam sql prepare over many queries).
    private readonly Dictionary<uint, string> _typeNames = new();
    private readonly Dictionary<(uint Table, short Column), (bool NotNull, bool IsTable)> _facts = new();

    public PostgresSchemaDescriber(PostgresSession session)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
    }

    /// <inheritdoc />
    public async Task<QueryDescription> DescribeAsync(RegisteredQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var mayNull = PgSqlText.Scan(query.Sql).Statements.Any(s => s.MayNullTableColumns);

        List<NpgsqlDbColumn>? columns = null;
        var resultSets = 0;
        var command = (NpgsqlCommand)_session.CreateCommand(query.Sql);
        await using (command.ConfigureAwait(false))
        {
            foreach (var parameter in query.Parameters)
            {
                // As the generated code sends it; "" (DateTime, typed by its Kind at runtime) lets PostgreSQL infer it.
                command.Parameters.Add(parameter.StoreType.Length == 0
                    ? new NpgsqlParameter(parameter.Name, NpgsqlDbType.Unknown) { Value = DBNull.Value }
                    : new NpgsqlParameter { ParameterName = parameter.Name, DataTypeName = parameter.StoreType, Value = DBNull.Value });
            }

            try
            {
                var reader = await command.ExecuteReaderAsync(CommandBehavior.SchemaOnly, cancellationToken).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    do
                    {
                        if (reader.FieldCount > 0)
                        {
                            resultSets++;
                            columns ??= (await reader.GetColumnSchemaAsync(cancellationToken).ConfigureAwait(false)).Cast<NpgsqlDbColumn>().ToList();
                        }
                    }
                    while (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false));
                }
            }
            catch (PostgresException exception)
            {
                var hint = exception.SqlState == PostgresErrorCodes.DatatypeMismatch
                    ? " (if a parameter needs a specific PostgreSQL type such as jsonb or an enum, add [SqlParam(\"type\")] or cast it in SQL)"
                    : "";
                throw new SqlDescribeException(
                    exception.SqlState == PostgresErrorCodes.InsufficientPrivilege ? DescribeFailure.PermissionDenied : DescribeFailure.CompileError,
                    $"{exception.SqlState}: {exception.MessageText}{hint}",
                    exception);
            }
        }

        if (resultSets > 1)
        {
            throw new SqlDescribeException(DescribeFailure.CompileError, $"It returns {resultSets} result sets; a [Sql] method reads one.");
        }

        if (columns is null)
        {
            return new QueryDescription(Array.Empty<DescribedColumn>(), null, null);
        }

        var typeNames = await TypeNamesAsync(columns.Select(c => c.TypeOID).Distinct().ToArray(), cancellationToken).ConfigureAwait(false);
        var facts = await ColumnFactsAsync(columns, cancellationToken).ConfigureAwait(false);
        var described = new List<DescribedColumn>(columns.Count);
        for (var i = 0; i < columns.Count; i++)
        {
            var column = columns[i];
            var type = typeNames.TryGetValue(column.TypeOID, out var name) ? name : column.DataTypeName;
            bool? nullable = column.TableOID == 0 || column.ColumnAttributeNumber is not { } attnum
                ? null
                : attnum < 0
                    ? false // a system column (xmin, ctid) is never NULL
                    : facts.TryGetValue((column.TableOID, attnum), out var fact) && fact.IsTable
                        ? fact.NotNull ? (mayNull ? null : false) : true
                        : null; // a view's columns say nothing about NULL
            described.Add(new DescribedColumn(i, column.ColumnName, type, nullable != false) { NullabilityKnown = nullable is not null });
        }

        // The statement was accepted with the parameter types the generated code sends; there is nothing else to infer.
        return new QueryDescription(described, null, null);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<DescribedColumn>?> DescribeTableAsync(string schema, string table, CancellationToken cancellationToken)
    {
        var command = (NpgsqlCommand)_session.CreateCommand(TableSql);
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.Add(new NpgsqlParameter<string>("schema", NpgsqlDbType.Text) { TypedValue = schema });
            command.Parameters.Add(new NpgsqlParameter<string>("table", NpgsqlDbType.Text) { TypedValue = table });
            var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                var columns = new List<DescribedColumn>();
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    columns.Add(new DescribedColumn(reader.GetInt16(0) - 1, reader.GetString(1), reader.GetString(2), reader.GetBoolean(3)));
                }

                return columns.Count == 0 ? null : columns;
            }
        }
    }

    /// <summary>Always false: PostgreSQL describes every statement without running it, so nothing is ever run for its shape.</summary>
    public Task<bool> IsFixtureAsync(CancellationToken cancellationToken) => Task.FromResult(false);

    /// <summary>Not supported: PostgreSQL describes every statement without running it.</summary>
    public Task<IReadOnlyList<DescribedColumn>> ExecuteForShapeAsync(RegisteredQuery query, CancellationToken cancellationToken) =>
        throw new NotSupportedException("PostgreSQL describes every statement without running it.");

    /// <inheritdoc />
    public bool Fits(string storeType, string kind) => PgTypeNames.Fits(storeType, kind);

    /// <inheritdoc />
    public bool SameType(string expected, string described) =>
        string.Equals(PgTypeNames.Normalize(expected), PgTypeNames.Normalize(described), StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc />
    public bool ParameterTypesAgree(string given, string inferred) => SameType(given, inferred);

    private async Task<Dictionary<uint, string>> TypeNamesAsync(uint[] wanted, CancellationToken cancellationToken)
    {
        var names = _typeNames;
        var oids = wanted.Where(o => !names.ContainsKey(o)).ToArray();
        if (oids.Length == 0)
        {
            return names;
        }

        var command = (NpgsqlCommand)_session.CreateCommand(TypeNamesSql);
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.Add(new NpgsqlParameter<uint[]>("oids", NpgsqlDbType.Array | NpgsqlDbType.Oid) { TypedValue = oids });
            var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    names[reader.GetFieldValue<uint>(0)] = reader.GetString(1);
                }
            }
        }

        return names;
    }

    private async Task<Dictionary<(uint Table, short Column), (bool NotNull, bool IsTable)>> ColumnFactsAsync(List<NpgsqlDbColumn> columns, CancellationToken cancellationToken)
    {
        var facts = _facts;
        var keys = columns
            .Where(c => c.TableOID != 0 && c.ColumnAttributeNumber > 0)
            .Select(c => (Table: c.TableOID, Column: c.ColumnAttributeNumber!.Value))
            .Distinct()
            .Where(k => !facts.ContainsKey(k))
            .ToList();
        if (keys.Count == 0)
        {
            return facts;
        }

        var command = (NpgsqlCommand)_session.CreateCommand(ColumnFactsSql);
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.Add(new NpgsqlParameter<uint[]>("rels", NpgsqlDbType.Array | NpgsqlDbType.Oid) { TypedValue = keys.Select(k => k.Table).ToArray() });
            command.Parameters.Add(new NpgsqlParameter<short[]>("nums", NpgsqlDbType.Array | NpgsqlDbType.Smallint) { TypedValue = keys.Select(k => k.Column).ToArray() });
            var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    // Ordinary, partitioned and foreign tables carry NOT NULL; views and materialized views don't.
                    var kind = reader.GetString(3);
                    facts[(reader.GetFieldValue<uint>(0), reader.GetInt16(1))] = (reader.GetBoolean(2), kind is "r" or "p" or "f");
                }
            }
        }

        return facts;
    }
}
