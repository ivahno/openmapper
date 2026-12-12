using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;
using OpenAutoMapper.Sql.Composition;

namespace OpenAutoMapper.Sql.Postgres;

/// <summary>
/// The composition dialect of this provider (ADR 0004 D3): what OData's composer needs to write and run SQL here.
/// Generated <c>[Sql]</c> methods that return <c>SqlSource&lt;T&gt;</c> pass <see cref="Instance"/>.
/// "Quoted" identifiers, LIMIT/OFFSET, LIKE escaping with '!', positional $n parameters per statement (typed
/// <c>NpgsqlParameter&lt;T&gt;</c>, unnamed), NULLS FIRST/LAST to match OData's null ordering, and an
/// <see cref="NpgsqlBatch"/> for one round trip.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class PostgresDialect : ISqlDialect
{
    private static readonly string[] _cachedPlaceholders = CreatePlaceholders(64);
    private static readonly EmptyBatchScope _emptyBatchScope = new();

    private PostgresDialect()
    {
    }

    public static PostgresDialect Instance { get; } = new();

    public bool PagingNeedsOrderBy => false;

    public void AppendIdentifier(StringBuilder sb, string identifier)
    {
        ArgumentNullException.ThrowIfNull(sb);
        ArgumentNullException.ThrowIfNull(identifier);
        sb.Append('"');
        if (identifier.Contains('"', StringComparison.Ordinal))
        {
            sb.Append(identifier.Replace("\"", "\"\"", StringComparison.Ordinal));
        }
        else
        {
            sb.Append(identifier);
        }

        sb.Append('"');
    }

    // Npgsql's positional mode numbers parameters per batch command, so every statement gets its own scope.
    public ParameterScope CreateBatchScope() => _emptyBatchScope;

    public ParameterScope CreateStatementScope(ParameterScope batchScope) => new Scope();

    public void AppendPaging(SqlWriter writer, SqlParam take, SqlParam? skip)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.Append(" LIMIT ").Param(take);
        if (skip is not null)
        {
            writer.Append(" OFFSET ").Param(skip);
        }
    }

    public void AppendFunction(SqlWriter writer, ScalarFunction scalarFunction, ValueKind argumentKind, ReadOnlySpan<Action<SqlWriter>> arguments)
    {
        ArgumentNullException.ThrowIfNull(writer);
        var w = writer;

        switch (scalarFunction)
        {
            case ScalarFunction.ToLower:
                w.Call("lower", arguments);
                break;
            case ScalarFunction.ToUpper:
                w.Call("upper", arguments);
                break;
            case ScalarFunction.Trim:
                w.Call("btrim", arguments);
                break;
            case ScalarFunction.Length:
                w.Call("char_length", arguments);
                break;
            case ScalarFunction.IndexOf:
                w.Append("(strpos(");
                arguments[0](w);
                w.Append(", ");
                arguments[1](w);
                w.Append(") - 1)");
                break;
            case ScalarFunction.Substring:
                // substr takes integer positions: a bigint argument (a bigint column, or arithmetic that stays Edm.Int64)
                // would find no function (42883). A value beyond integer is then a data error (22003), as on SQL Server.
                w.Append("substr(");
                arguments[0](w);
                w.Append(", CAST(");
                arguments[1](w);
                w.Append(" AS integer) + 1");
                if (arguments.Length > 2)
                {
                    w.Append(", CAST(");
                    arguments[2](w);
                    w.Append(" AS integer)");
                }

                w.Append(')');
                break;
            case ScalarFunction.Concat:
                // || is null when either side is (concat() would treat null as empty).
                w.Append('(');
                arguments[0](w);
                w.Append(" || ");
                arguments[1](w);
                w.Append(')');
                break;
            case ScalarFunction.Year:
                AppendPart(w, "YEAR", false, argumentKind, arguments[0]);
                break;
            case ScalarFunction.Month:
                AppendPart(w, "MONTH", false, argumentKind, arguments[0]);
                break;
            case ScalarFunction.Day:
                AppendPart(w, "DAY", false, argumentKind, arguments[0]);
                break;
            case ScalarFunction.Hour:
                AppendPart(w, "HOUR", false, argumentKind, arguments[0]);
                break;
            case ScalarFunction.Minute:
                AppendPart(w, "MINUTE", false, argumentKind, arguments[0]);
                break;
            case ScalarFunction.Second:
                AppendPart(w, "SECOND", true, argumentKind, arguments[0]);   // EXTRACT(SECOND …) includes the fraction
                break;
            case ScalarFunction.Date:
                w.Append("CAST(");
                AppendTemporal(w, argumentKind, arguments[0]);
                w.Append(" AS date)");
                break;
            case ScalarFunction.Time:
                w.Append("CAST(");
                AppendTemporal(w, argumentKind, arguments[0]);
                w.Append(" AS time)");
                break;
            case ScalarFunction.Now:
                w.Append("now()");
                break;
            case ScalarFunction.LocalNow:
                // The transaction's UTC time as a timestamp, plus the zone's offset (seconds).
                w.Append("((now() AT TIME ZONE 'UTC') + make_interval(secs => ");
                arguments[0](w);
                w.Append("))");
                break;
            case ScalarFunction.Round when argumentKind is ValueKind.Double or ValueKind.Single:
                // round(double precision) breaks ties to even; numeric rounds them away from zero, as SQL Server does.
                w.Append("CAST(round(CAST(");
                arguments[0](w);
                w.Append(" AS numeric)) AS double precision)");
                break;
            case ScalarFunction.Round:
                w.Call("round", arguments);
                break;
            case ScalarFunction.Floor:
                w.Call("floor", arguments);
                break;
            case ScalarFunction.Ceiling:
                w.Call("ceil", arguments);
                break;
            default:
                throw new NotSupportedException($"Function {scalarFunction} is not supported by the PostgreSQL dialect.");
        }
    }

    // Date parts of a timestamptz are taken in UTC, as SQL Server's dialect does with SWITCHOFFSET.
    private static void AppendTemporal(SqlWriter x, ValueKind argumentKind, Action<SqlWriter> arg)
    {
        if (argumentKind == ValueKind.DateTimeOffset)
        {
            x.Append("((");
            arg(x);
            x.Append(") AT TIME ZONE 'UTC')");
        }
        else
        {
            arg(x);
        }
    }

    private static void AppendPart(SqlWriter w, string part, bool floor, ValueKind argumentKind, Action<SqlWriter> arg)
    {
        w.Append(floor ? "CAST(FLOOR(EXTRACT(" : "CAST(EXTRACT(").Append(part).Append(" FROM ");
        AppendTemporal(w, argumentKind, arg);
        w.Append(floor ? ")) AS integer)" : ") AS integer)");
    }

    public void AppendAggregate(SqlWriter writer, AggregateKind aggregate, ValueKind source, Action<SqlWriter>? argument)
    {
        ArgumentNullException.ThrowIfNull(writer);
        var w = writer;
        switch (aggregate)
        {
            case AggregateKind.Count:
                w.Append("COUNT(*)");   // bigint
                return;
            case AggregateKind.CountDistinct:
                w.Append("COUNT(DISTINCT ");
                argument!(w);
                w.Append(')');
                return;
            case AggregateKind.Sum when source == ValueKind.Int64:
                w.Append("CAST(SUM(");   // sum(int8) is numeric
                argument!(w);
                w.Append(") AS bigint)");
                return;
            case AggregateKind.Average when ValueKinds.IsIntegral(source):
                w.Append("AVG(CAST(");
                argument!(w);
                w.Append(" AS double precision))");
                return;
            case AggregateKind.Average when source == ValueKind.Single:
                w.Append("CAST(AVG(");   // avg(real) is double precision
                argument!(w);
                w.Append(") AS real)");
                return;
            default:
                w.Call(aggregate switch { AggregateKind.Sum => "SUM", AggregateKind.Average => "AVG", AggregateKind.Min => "MIN", _ => "MAX" }, [argument!]);
                return;
        }
    }

    // PostgreSQL sorts NULLs last ascending; OData puts them first ascending and last descending.
    public void AppendNullOrdering(StringBuilder sb, bool descending, bool nullable)
    {
        ArgumentNullException.ThrowIfNull(sb);
        if (nullable)
        {
            sb.Append(descending ? " NULLS LAST" : " NULLS FIRST");
        }
    }

    public string Constant(bool value) => value ? "TRUE" : "FALSE";

    public Task<ComposedReader> ExecuteReaderAsync(ISqlSession session, IReadOnlyList<ComposedStatement> statements, ParameterScope batchScope, CancellationToken cancellationToken) =>
        ExecuteReaderAsync(session, statements, batchScope, CommandBehavior.Default, cancellationToken);

    public async Task<ComposedReader> ExecuteReaderAsync(ISqlSession session, IReadOnlyList<ComposedStatement> statements, ParameterScope batchScope, CommandBehavior behavior, CancellationToken cancellationToken)
    {
        var pg = session as PostgresSession ?? throw new ArgumentException("The PostgreSQL dialect runs on a PostgresSession.", nameof(session));
        ArgumentNullException.ThrowIfNull(statements);
        if (statements.Count == 1)
        {
            var command = pg.CreateCommand(statements[0].Sql);
            try
            {
                var parameters = statements[0].Scope.Parameters;
                for (var i = 0; i < parameters.Count; i++)
                {
                    command.Parameters.Add(parameters[i]);
                }

                return new ComposedReader(await command.ExecuteReaderAsync(behavior, cancellationToken).ConfigureAwait(false), command);
            }
            catch
            {
                await command.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        // Positional parameters allow one statement per command: several statements go in one NpgsqlBatch.
        var batch = new NpgsqlBatch(pg.Connection, pg.Transaction);
        try
        {
            if (pg.CommandTimeout is { } timeout)
            {
                batch.Timeout = timeout;
            }

            for (var i = 0; i < statements.Count; i++)
            {
                var s = statements[i];
                var command = new NpgsqlBatchCommand(s.Sql);
                var parameters = s.Scope.Parameters;
                for (var j = 0; j < parameters.Count; j++)
                {
                    command.Parameters.Add((NpgsqlParameter)parameters[j]);
                }

                batch.BatchCommands.Add(command);
            }

            return new ComposedReader(await batch.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false), batch);
        }
        catch
        {
            await batch.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>SQLSTATE class 22 (data exception): division by zero, numeric out of range, invalid argument…</summary>
    public bool IsDataError(DbException exception) =>
        exception is PostgresException { SqlState: { } state } && state.StartsWith("22", StringComparison.Ordinal);

    /// <summary>
    /// Npgsql's command timeout (an <see cref="NpgsqlException"/> over a <see cref="TimeoutException"/>, for commands and
    /// batches), the server's statement_timeout (57014) or lock_timeout (55P03). A cancelled token throws
    /// OperationCanceledException instead.
    /// </summary>
    public bool IsTimeout(DbException exception) =>
        exception is NpgsqlException { InnerException: TimeoutException } or PostgresException { SqlState: "57014" or "55P03" };

    /// <summary>
    /// Npgsql throws an <see cref="NpgsqlException"/> over a <see cref="TimeoutException"/> both when the pool has no
    /// free connection within the connection's Timeout ("The connection pool has been exhausted") and when the server
    /// doesn't answer in time; a refused connection carries a SocketException instead.
    /// </summary>
    public bool IsOpenTimeout(Exception exception, DbConnection connection, TimeSpan waited) =>
        exception is NpgsqlException { InnerException: TimeoutException };

    private sealed class Scope : ParameterScope
    {
        private readonly Dictionary<SqlParam, string> _placeholders = new(ReferenceEqualityComparer.Instance);
        private readonly List<DbParameter> _parameters = [];

        public override IReadOnlyList<DbParameter> Parameters => _parameters;

        public override string Placeholder(SqlParam parameter)
        {
            if (_placeholders.TryGetValue(parameter, out var placeholder))
            {
                return placeholder;
            }

            string? cast = null;
            if (parameter.IsBaseParameter)
            {
                _parameters.Add(parameter.CreateBaseParameter());
            }
            else if (PostgresParameters.TextForInfinity(parameter.StoreType, parameter.Value) is var (text, sqlType))
            {
                // A date Npgsql would send as ±infinity: text, cast here to the type it stands for.
                _parameters.Add(new NpgsqlParameter<string> { TypedValue = text });
                cast = sqlType;
            }
            else
            {
                _parameters.Add(PostgresParameters.FromStoreType(parameter.StoreType, parameter.Value));
            }

            var index = _parameters.Count;
            placeholder = index <= _cachedPlaceholders.Length
                ? _cachedPlaceholders[index - 1]
                : "$" + index.ToString(CultureInfo.InvariantCulture);
            Registered(placeholder, parameter);
            if (cast is not null)
            {
                placeholder = "CAST(" + placeholder + " AS " + cast + ")";
            }

            _placeholders[parameter] = placeholder;
            return placeholder;
        }
    }

    private static string[] CreatePlaceholders(int count)
    {
        var list = new string[count];
        for (var i = 0; i < count; i++)
        {
            list[i] = "$" + (i + 1).ToString(CultureInfo.InvariantCulture);
        }

        return list;
    }

    private sealed class EmptyBatchScope : ParameterScope
    {
        public override IReadOnlyList<DbParameter> Parameters => Array.Empty<DbParameter>();

        public override string Placeholder(SqlParam parameter) => throw new NotSupportedException("Use a statement scope on PostgreSQL.");
    }
}
