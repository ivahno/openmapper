#nullable enable

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using OpenAutoMapper.Sql.Schema;

namespace OpenAutoMapper.Sql.SqlServer;

/// <summary>
/// Describes registered queries with <c>sp_describe_first_result_set</c> and <c>sp_describe_undeclared_parameters</c>
/// (nothing runs). A query SQL Server can't describe that way (temp tables, branches of different shapes, dynamic SQL)
/// can be run to learn its shape, with NULL parameters inside a transaction that is rolled back, and only on a
/// database carrying the fixture marker (the database extended property <c>oam.fixture = 1</c>).
/// Uses the session's connection and transaction, so a test can change the schema in a transaction and check it.
/// </summary>
public sealed class SqlServerSchemaDescriber : ISqlSchemaDescriber
{
    /// <summary>The database extended property that marks a disposable fixture database.</summary>
    public const string FixtureProperty = "oam.fixture";

    private readonly SqlServerSession _session;

    public SqlServerSchemaDescriber(SqlServerSession session)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
    }

    public async Task<QueryDescription> DescribeAsync(RegisteredQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var columns = await DescribeResultAsync(query.Sql, Declarations(query.Parameters), cancellationToken).ConfigureAwait(false);
        var (parameters, note) = await InferParametersAsync(query, cancellationToken).ConfigureAwait(false);
        return new QueryDescription(columns, parameters, note);
    }

    public async Task<IReadOnlyList<DescribedColumn>?> DescribeTableAsync(string schema, string table, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(table);
        try
        {
            return await DescribeResultAsync($"SELECT * FROM {Quote(schema)}.{Quote(table)};", "", cancellationToken).ConfigureAwait(false);
        }
        catch (SqlDescribeException exception) when (exception.InnerException is SqlException sql && sql.Errors.Cast<SqlError>().Any(e => e.Number == 208))
        {
            return null; // invalid object name: the table or view doesn't exist
        }
    }

    private async Task<List<DescribedColumn>> DescribeResultAsync(string sql, string declarations, CancellationToken cancellationToken)
    {
        var columns = new List<DescribedColumn>();
        try
        {
            using var describe = Command("EXEC sys.sp_describe_first_result_set @tsql = @sql, @params = @params;", sql, declarations);
            using var reader = await describe.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            var name = reader.GetOrdinal("name");
            var type = reader.GetOrdinal("system_type_name");
            var nullable = reader.GetOrdinal("is_nullable");
            var ordinal = reader.GetOrdinal("column_ordinal");
            var hidden = reader.GetOrdinal("is_hidden");
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (!reader.IsDBNull(hidden) && reader.GetBoolean(hidden))
                {
                    continue;
                }

                columns.Add(new DescribedColumn(
                    reader.GetInt32(ordinal) - 1,
                    reader.IsDBNull(name) ? "" : reader.GetString(name),
                    reader.IsDBNull(type) ? "" : reader.GetString(type),
                    reader.IsDBNull(nullable) || reader.GetBoolean(nullable)));
            }
        }
        catch (SqlException exception)
        {
            throw Classify(exception);
        }

        return columns;
    }

    public async Task<bool> IsFixtureAsync(CancellationToken cancellationToken)
    {
        using var command = _session.CreateCommand("SELECT CONVERT(nvarchar(100), value) FROM sys.extended_properties WHERE class = 0 AND name = @name;");
        command.Parameters.Add(SqlServerParameters.NVarChar("@name", FixtureProperty, 128));
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value is string text && text == "1";
    }

    public async Task<IReadOnlyList<DescribedColumn>> ExecuteForShapeAsync(RegisteredQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!await IsFixtureAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException($"Refusing to run '{query.Name}': the database has no '{FixtureProperty}' marker, so it is not a disposable fixture.");
        }

        // Inside the caller's transaction a savepoint, otherwise a transaction of our own; rolled back either way.
        var outer = _session.Transaction as SqlTransaction;
        var transaction = outer ?? (SqlTransaction)await _session.Connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        const string Savepoint = "oam_shape";
        IReadOnlyList<DescribedColumn> columns;
        try
        {
            if (outer is not null)
            {
                outer.Save(Savepoint);
            }

            using var command = (SqlCommand)_session.Connection.CreateCommand();
            command.CommandText = query.Sql;
            command.Transaction = transaction;
            command.CommandTimeout = _session.CommandTimeout ?? command.CommandTimeout;
            foreach (var parameter in query.Parameters)
            {
                command.Parameters.Add(parameter.IsTable
                    ? SqlServerParameters.Structured(parameter.Name, parameter.StoreType, null)
                    : SqlServerParameters.FromStoreType(parameter.Name, parameter.StoreType, null));
            }

            using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            {
                columns = reader.GetColumnSchema()
                    .Select((c, i) => new DescribedColumn(c.ColumnOrdinal ?? i, c.ColumnName ?? "", TypeOf(c), c.AllowDBNull ?? true))
                    .ToList();
            }
        }
        catch
        {
            // The run failed; it may have doomed the transaction, so the rollback may fail too. Keep the run's error.
            await RollBackAsync(outer, transaction, Savepoint, quietly: true).ConfigureAwait(false);
            throw;
        }

        await RollBackAsync(outer, transaction, Savepoint, quietly: false).ConfigureAwait(false);
        return columns;
    }

    private static async Task RollBackAsync(SqlTransaction? outer, SqlTransaction transaction, string savepoint, bool quietly)
    {
        try
        {
            if (outer is not null)
            {
                outer.Rollback(savepoint);
            }
            else
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception) when (quietly)
        {
        }
        finally
        {
            if (outer is null)
            {
                await transaction.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    public bool Fits(string storeType, string kind)
    {
        ArgumentNullException.ThrowIfNull(storeType);
        ArgumentNullException.ThrowIfNull(kind);
        return BaseName(storeType) switch
        {
            "bit" => kind == "Boolean",
            "tinyint" => kind is "Byte" or "Enum",
            "smallint" => kind is "Int16" or "Enum",
            "int" => kind is "Int32" or "Enum",
            "bigint" => kind is "Int64" or "Enum",
            "decimal" or "numeric" or "money" or "smallmoney" => kind == "Decimal",
            "float" => kind == "Double",
            "real" => kind == "Single",
            "char" or "varchar" or "nchar" or "nvarchar" or "text" or "ntext" or "xml" => kind == "String",
            "date" => kind is "DateTime" or "DateOnly",
            "datetime" or "datetime2" or "smalldatetime" => kind == "DateTime",
            "datetimeoffset" => kind == "DateTimeOffset",
            "time" => kind is "TimeSpan" or "TimeOnly",
            "uniqueidentifier" => kind == "Guid",
            "binary" or "varbinary" or "image" or "rowversion" or "timestamp" => kind == "Bytes",
            _ => false,
        };
    }

    public bool SameType(string expected, string described) =>
        string.Equals(Canonical(expected), Canonical(described), StringComparison.Ordinal);

    /// <summary>
    /// One spelling per type: defaults made explicit as SQL Server describes them (datetime2 = datetime2(7),
    /// decimal = decimal(18,0), varchar = varchar(1)), rowversion = timestamp, float(n) = float or real.
    /// </summary>
    private static string Canonical(string type)
    {
        var text = Normalize(type);
        var name = BaseName(text);
        var hasArgs = text.Length > name.Length;
        return name switch
        {
            "datetime2" or "time" or "datetimeoffset" when !hasArgs => name + "(7)",
            "decimal" or "numeric" when !hasArgs => name + "(18,0)",
            "decimal" or "numeric" when !text.Contains(',', StringComparison.Ordinal) => text.TrimEnd(')') + ",0)",
            "char" or "varchar" or "nchar" or "nvarchar" or "binary" or "varbinary" when !hasArgs => name + "(1)",
            "float" when hasArgs => int.TryParse(text.AsSpan(6, text.Length - 7), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var bits) && bits <= 24 ? "real" : "float",
            _ => text,
        };
    }

    public bool ParameterTypesAgree(string given, string inferred)
    {
        var a = BaseName(given);
        var b = BaseName(inferred);
        return a == b || Family(a) is { } family && family == Family(b);
    }

    private static string? Family(string baseName) =>
        baseName switch
        {
            // Lengths differ freely (over-long values widen); unicode and non-unicode do not mix: a varchar
            // column compared with an nvarchar parameter is converted (scanned), and the reverse loses characters.
            "char" or "varchar" => "ansi",
            "nchar" or "nvarchar" => "unicode",
            "binary" or "varbinary" or "rowversion" or "timestamp" => "binary",
            "tinyint" or "smallint" or "int" or "bigint" => "integer",
            "decimal" or "numeric" => "decimal",
            _ => null,
        };

    private static string Normalize(string type)
    {
        var text = type.Replace(" ", "", StringComparison.Ordinal).ToLowerInvariant();
        return text == "rowversion" ? "timestamp" : text;
    }

    private static string BaseName(string type)
    {
        var text = Normalize(type);
        var open = text.IndexOf('(', StringComparison.Ordinal);
        return open < 0 ? text : text.Substring(0, open);
    }

    private static string Quote(string name) => "[" + name.Replace("]", "]]", StringComparison.Ordinal) + "]";

    private static string Declarations(IEnumerable<RegisteredParameter> parameters) =>
        string.Join(", ", parameters.Select(p => p.Name + " " + (p.StoreType.Length == 0 ? "sql_variant" : p.StoreType) + (p.IsTable ? " READONLY" : "")));

    private SqlCommand Command(string text, string sql, string declarations)
    {
        var command = _session.CreateCommand(text);
        command.Parameters.Add(SqlServerParameters.NVarChar("@sql", sql, -1));
        command.Parameters.Add(SqlServerParameters.NVarChar("@params", declarations, -1));
        return command;
    }

    /// <summary>
    /// The types SQL Server infers for the non-table parameters. All at once first; if that fails (a parameter it
    /// can't infer), one at a time with the others declared, so one odd parameter doesn't hide the rest.
    /// </summary>
    private async Task<(IReadOnlyList<DescribedParameter>? Parameters, string? Note)> InferParametersAsync(RegisteredQuery query, CancellationToken cancellationToken)
    {
        var scalars = query.Parameters.Where(p => !p.IsTable).ToList();
        if (scalars.Count == 0)
        {
            return (Array.Empty<DescribedParameter>(), null);
        }

        try
        {
            return (await InferAsync(query.Sql, query.Parameters.Where(p => p.IsTable), cancellationToken).ConfigureAwait(false), null);
        }
        catch (SqlException)
        {
            var inferred = new List<DescribedParameter>();
            var notes = new List<string>();
            foreach (var parameter in scalars)
            {
                try
                {
                    var one = await InferAsync(query.Sql, query.Parameters.Where(p => p != parameter), cancellationToken).ConfigureAwait(false);
                    inferred.AddRange(one);
                }
                catch (SqlException exception)
                {
                    notes.Add($"{parameter.Name}: {exception.Message}");
                }
            }

            return (inferred, notes.Count == 0 ? null : "SQL Server could not infer " + string.Join("; ", notes));
        }
    }

    private async Task<IReadOnlyList<DescribedParameter>> InferAsync(string sql, IEnumerable<RegisteredParameter> declared, CancellationToken cancellationToken)
    {
        using var command = Command("EXEC sys.sp_describe_undeclared_parameters @tsql = @sql, @params = @params;", sql, Declarations(declared));
        var result = new List<DescribedParameter>();
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var name = reader.GetOrdinal("name");
        var type = reader.GetOrdinal("suggested_system_type_name");
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result.Add(new DescribedParameter(reader.GetString(name), reader.IsDBNull(type) ? "" : reader.GetString(type)));
        }

        return result;
    }

    /// <summary>
    /// A compile error (an object or column that no longer exists, a parameter it doesn't know) means drift; the
    /// 11500-range describe errors alone mean "can't describe without running" (temp tables, branches, dynamic SQL).
    /// </summary>
    private static SqlDescribeException Classify(SqlException exception)
    {
        var numbers = exception.Errors.Cast<SqlError>().Select(e => e.Number).Where(n => n != 11501).ToList();
        var failure = numbers.Any(n => n is 229 or 230 or 262 or 297 or 300 or 916)
            ? DescribeFailure.PermissionDenied // describing needs the permissions running would need
            : numbers.Count > 0 && numbers.All(n => n is >= 11500 and < 11600) ? DescribeFailure.NotDescribable : DescribeFailure.CompileError;
        var message = string.Join(" ", exception.Errors.Cast<SqlError>().Where(e => e.Number != 11501).Select(e => $"{e.Message} (error {e.Number})").Distinct());
        return new SqlDescribeException(failure, message.Length == 0 ? exception.Message : message, exception);
    }

    private static string TypeOf(DbColumn column)
    {
        var name = (column.DataTypeName ?? "").ToLowerInvariant();
        return name switch
        {
            "char" or "varchar" or "nchar" or "nvarchar" or "binary" or "varbinary" =>
                $"{name}({(column.ColumnSize is null or < 0 or > 8000 ? "max" : column.ColumnSize.Value.ToString(System.Globalization.CultureInfo.InvariantCulture))})",
            "decimal" or "numeric" => $"{name}({column.NumericPrecision},{column.NumericScale})",
            "datetime2" or "datetimeoffset" or "time" when column.NumericScale is >= 0 and <= 7 =>
                $"{name}({column.NumericScale.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)})",
            _ => name,
        };
    }
}
