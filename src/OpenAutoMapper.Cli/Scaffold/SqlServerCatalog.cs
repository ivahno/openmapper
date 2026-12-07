using System.Globalization;
using OpenAutoMapper.Cli.Infrastructure;
using OpenAutoMapper.Sql.Schema;
using OpenAutoMapper.Sql.SqlServer;

namespace OpenAutoMapper.Cli.Scaffold;

/// <summary>
/// Reads tables, views and procedures. Column types and nullability come from the same describe call the schema check
/// uses (so scaffolded metadata passes it as written); key, identity and computed flags from the catalog views.
/// Runs nothing but catalog and describe queries, except a procedure SQL Server can't describe, and only when the
/// caller asks and the database carries the fixture marker.
/// </summary>
internal sealed class SqlServerCatalog(SqlServerSession session)
{
    private readonly SqlServerSchemaDescriber _describer = new(session);

    public Task<bool> IsFixtureAsync(CancellationToken cancellationToken) => _describer.IsFixtureAsync(cancellationToken);

    public async Task<string> DefaultSchemaAsync(CancellationToken cancellationToken)
    {
        using var command = session.CreateCommand("SELECT SCHEMA_NAME();");
        return (string?)await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? "dbo";
    }

    public async Task<IReadOnlyList<(string Schema, string Name, bool IsView)>> ObjectsAsync(CancellationToken cancellationToken)
    {
        var result = new List<(string, string, bool)>();
        using var command = session.CreateCommand(
            "SELECT s.name, o.name, CASE o.type WHEN 'V' THEN 1 ELSE 0 END FROM sys.objects AS o JOIN sys.schemas AS s ON s.schema_id = o.schema_id " +
            "WHERE o.type IN ('U', 'V') AND o.is_ms_shipped = 0 ORDER BY s.name, o.name;");
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result.Add((reader.GetString(0), reader.GetString(1), reader.GetInt32(2) == 1));
        }

        return result;
    }

    public async Task<IReadOnlyList<(string Schema, string Name)>> ProceduresAsync(CancellationToken cancellationToken)
    {
        var result = new List<(string, string)>();
        using var command = session.CreateCommand(
            "SELECT s.name, p.name FROM sys.procedures AS p JOIN sys.schemas AS s ON s.schema_id = p.schema_id WHERE p.is_ms_shipped = 0 ORDER BY s.name, p.name;");
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result.Add((reader.GetString(0), reader.GetString(1)));
        }

        return result;
    }

    public async Task<Dictionary<(string Schema, string Name), Dictionary<string, (bool Key, bool Identity, bool Computed, string Type)>>> AllColumnFlagsAsync(CancellationToken cancellationToken)
    {
        var result = new Dictionary<(string Schema, string Name), Dictionary<string, (bool Key, bool Identity, bool Computed, string Type)>>(ObjectKeyComparer.Instance);
        using var command = session.CreateCommand(
            "SELECT s.name, o.name, c.name, CAST(CASE WHEN EXISTS (SELECT 1 FROM sys.index_columns AS ic JOIN sys.indexes AS i ON i.object_id = ic.object_id AND i.index_id = ic.index_id " +
            "WHERE i.is_primary_key = 1 AND ic.object_id = c.object_id AND ic.column_id = c.column_id) THEN 1 ELSE 0 END AS bit), c.is_identity, c.is_computed, TYPE_NAME(c.user_type_id) " +
            "FROM sys.columns AS c JOIN sys.objects AS o ON o.object_id = c.object_id JOIN sys.schemas AS s ON s.schema_id = o.schema_id " +
            "WHERE o.type IN ('U', 'V') AND o.is_ms_shipped = 0;");
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var key = (reader.GetString(0), reader.GetString(1));
            if (!result.TryGetValue(key, out var tableFlags))
            {
                tableFlags = new Dictionary<string, (bool, bool, bool, string)>(StringComparer.OrdinalIgnoreCase);
                result[key] = tableFlags;
            }

            tableFlags[reader.GetString(2)] = (reader.GetBoolean(3), reader.GetBoolean(4), reader.GetBoolean(5), reader.IsDBNull(6) ? "" : reader.GetString(6));
        }

        return result;
    }

    public async Task<CatalogTable> TableAsync(string schema, string name, bool isView, CancellationToken cancellationToken, Dictionary<string, (bool Key, bool Identity, bool Computed, string Type)>? preloadedFlags = null)
    {
        var described = await _describer.DescribeTableAsync(schema, name, cancellationToken).ConfigureAwait(false)
            ?? throw new CliException($"{schema}.{name} doesn't exist.");
        var flags = preloadedFlags;
        if (flags is null)
        {
            flags = new Dictionary<string, (bool Key, bool Identity, bool Computed, string Type)>(StringComparer.OrdinalIgnoreCase);
            using var command = session.CreateCommand(
                "SELECT c.name, CAST(CASE WHEN EXISTS (SELECT 1 FROM sys.index_columns AS ic JOIN sys.indexes AS i ON i.object_id = ic.object_id AND i.index_id = ic.index_id " +
                "WHERE i.is_primary_key = 1 AND ic.object_id = c.object_id AND ic.column_id = c.column_id) THEN 1 ELSE 0 END AS bit), c.is_identity, c.is_computed, TYPE_NAME(c.user_type_id) " +
                "FROM sys.columns AS c WHERE c.object_id = OBJECT_ID(@name);");
            command.Parameters.Add(SqlServerParameters.NVarChar("@name", Names.Quote(schema) + "." + Names.Quote(name), 600));
            using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                flags[reader.GetString(0)] = (reader.GetBoolean(1), reader.GetBoolean(2), reader.GetBoolean(3), reader.IsDBNull(4) ? "" : reader.GetString(4));
            }
        }

        // Key and identity belong to tables; a view column only passes them through.
        var columns = described.Select(c =>
        {
            flags.TryGetValue(c.Name, out var f);
            var type = c.StoreType.Length > 0 ? c.StoreType : f.Type; // CLR types (geography, hierarchyid, user CLR types)
            return new CatalogColumn(c.Name, type, c.IsNullable, !isView && f.Key, !isView && f.Identity, type.Equals("timestamp", StringComparison.OrdinalIgnoreCase), f.Computed);
        }).ToList();
        return new CatalogTable(schema, name, isView, columns);
    }

    private sealed class ObjectKeyComparer : IEqualityComparer<(string Schema, string Name)>
    {
        public static readonly ObjectKeyComparer Instance = new();

        public bool Equals((string Schema, string Name) x, (string Schema, string Name) y) =>
            string.Equals(x.Schema, y.Schema, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.Name, y.Name, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Schema, string Name) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Schema),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Name));
    }

    /// <summary>The procedure's parameters and first result set; null result when SQL Server can't describe it and it wasn't run.</summary>
    public async Task<CatalogProcedure> ProcedureAsync(string schema, string name, bool runOnFixture, CancellationToken cancellationToken)
    {
        var parameters = await ParametersAsync(schema, name, cancellationToken).ConfigureAwait(false);
        var procedure = new CatalogProcedure(schema, name, parameters, null, null);
        var (result, reason) = await ResultAsync(procedure.FullName, procedure.ExecSql, parameters, runOnFixture, cancellationToken).ConfigureAwait(false);
        return procedure with { Result = result, NotDescribableReason = reason };
    }

    /// <summary>The first result set of a statement or procedure call; null (with the reason) when it can't be learned without running it.</summary>
    public async Task<(IReadOnlyList<CatalogColumn>? Result, string? Reason)> ResultAsync(string name, string sql, IReadOnlyList<CatalogParameter> parameters, bool runOnFixture, CancellationToken cancellationToken)
    {
        var query = new RegisteredQuery(name, sql, "rows", parameters.Select(p => new RegisteredParameter(p.Name, p.StoreType, p.IsTable)).ToList(), []);
        try
        {
            var description = await _describer.DescribeAsync(query, cancellationToken).ConfigureAwait(false);
            return (description.Columns.Select(c => new CatalogColumn(c.Name, c.StoreType, c.IsNullable)).ToList(), null);
        }
        catch (SqlDescribeException exception) when (exception.Failure == DescribeFailure.NotDescribable)
        {
            if (!runOnFixture)
            {
                return (null, exception.Message);
            }

            if (!await _describer.IsFixtureAsync(cancellationToken).ConfigureAwait(false))
            {
                return (null, exception.Message + " It was not run: the database has no fixture marker.");
            }

            var columns = await _describer.ExecuteForShapeAsync(query, cancellationToken).ConfigureAwait(false);
            return (columns.Select(c => new CatalogColumn(c.Name, c.StoreType, c.IsNullable)).ToList(), null);
        }
        catch (SqlDescribeException exception)
        {
            throw new CliException($"SQL Server can't describe {name}: {exception.Message}");
        }
    }

    private async Task<IReadOnlyList<CatalogParameter>> ParametersAsync(string schema, string name, CancellationToken cancellationToken)
    {
        var result = new List<CatalogParameter>();
        using var command = session.CreateCommand(
            "SELECT p.name, t.is_table_type, SCHEMA_NAME(t.schema_id), t.name, TYPE_NAME(p.system_type_id), p.max_length, p.precision, p.scale " +
            "FROM sys.parameters AS p JOIN sys.types AS t ON t.user_type_id = p.user_type_id WHERE p.object_id = OBJECT_ID(@name) AND p.parameter_id > 0 ORDER BY p.parameter_id;");
        command.Parameters.Add(SqlServerParameters.NVarChar("@name", Names.Quote(schema) + "." + Names.Quote(name), 600));
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var isTable = reader.GetBoolean(1);
            var type = isTable
                ? reader.GetString(2) + "." + reader.GetString(3)
                : TypeName(reader.GetString(4), reader.GetInt16(5), reader.GetByte(6), reader.GetByte(7));
            result.Add(new CatalogParameter(reader.GetString(0), type, isTable));
        }

        return result;
    }

    /// <summary>A declaration type from sys.parameters' system type, max_length (bytes), precision and scale.</summary>
    internal static string TypeName(string type, short maxLength, byte precision, byte scale)
    {
        string Length(int length) => length < 0 ? "max" : length.ToString(CultureInfo.InvariantCulture);
        return type switch
        {
            "char" or "varchar" or "binary" or "varbinary" => $"{type}({Length(maxLength)})",
            "nchar" or "nvarchar" => $"{type}({Length(maxLength < 0 ? -1 : maxLength / 2)})",
            "decimal" or "numeric" => $"{type}({precision},{scale})",
            "datetime2" or "time" or "datetimeoffset" => $"{type}({scale})",
            _ => type,
        };
    }
}
