using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;
using OpenAutoMapper.Sql.Composition;

namespace OpenAutoMapper.Sql.Postgres;

/// <summary>
/// The composition dialect of this provider (ADR 0004 D3): what OData's composer needs to write and run SQL here.
/// Generated <c>[Sql]</c> methods that return <c>SqlSource&lt;T&gt;</c> pass <see cref="Instance"/>.
/// "Quoted" identifiers, LIMIT/OFFSET, LIKE … ESCAPE '!', positional $n parameters per statement (typed
/// <c>NpgsqlParameter&lt;T&gt;</c>, unnamed), NULLS FIRST/LAST to match OData's null ordering, and an
/// <see cref="NpgsqlBatch"/> for one round trip.
/// </summary>
public sealed class PostgresDialect : ISqlDialect
{
    private PostgresDialect()
    {
    }

    public static PostgresDialect Instance { get; } = new();

    public string Name => "postgres";

    public bool PagingNeedsOrderBy => false;

    // '!' rather than '\': with standard_conforming_strings=off, '\' inside a literal escapes the quote that ends it.
    public string LikeEscapeClause => " ESCAPE '!'";

    public void AppendIdentifier(StringBuilder sb, string identifier)
    {
        ArgumentNullException.ThrowIfNull(sb);
        ArgumentNullException.ThrowIfNull(identifier);
        sb.Append('"').Append(identifier.Replace("\"", "\"\"", StringComparison.Ordinal)).Append('"');
    }

    // Npgsql's positional mode numbers parameters per batch command, so every statement gets its own scope.
    public ParameterScope CreateBatchScope() => new Scope();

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

    public string EscapeLike(string literal)
    {
        ArgumentNullException.ThrowIfNull(literal);
        return literal.Replace("!", "!!", StringComparison.Ordinal).Replace("%", "!%", StringComparison.Ordinal).Replace("_", "!_", StringComparison.Ordinal);
    }

    public void AppendFunction(SqlWriter writer, ScalarFunction scalarFunction, ValueKind argumentKind, ReadOnlySpan<Action<SqlWriter>> arguments)
    {
        ArgumentNullException.ThrowIfNull(writer);
        var w = writer;
        var args = arguments.ToArray();

        // Date parts of a timestamptz are taken in UTC, as SQL Server's dialect does with SWITCHOFFSET.
        void Temporal(SqlWriter x)
        {
            if (argumentKind == ValueKind.DateTimeOffset)
            {
                x.Append("((");
                args[0](x);
                x.Append(") AT TIME ZONE 'UTC')");
            }
            else
            {
                args[0](x);
            }
        }

        void Part(string part, bool floor)
        {
            w.Append(floor ? "CAST(FLOOR(EXTRACT(" : "CAST(EXTRACT(").Append(part).Append(" FROM ");
            Temporal(w);
            w.Append(floor ? ")) AS integer)" : ") AS integer)");
        }

        switch (scalarFunction)
        {
            case ScalarFunction.ToLower:
                Call("lower", w, args);
                break;
            case ScalarFunction.ToUpper:
                Call("upper", w, args);
                break;
            case ScalarFunction.Trim:
                Call("btrim", w, args);
                break;
            case ScalarFunction.Length:
                Call("char_length", w, args);
                break;
            case ScalarFunction.IndexOf:
                w.Append("(strpos(");
                args[0](w);
                w.Append(", ");
                args[1](w);
                w.Append(") - 1)");
                break;
            case ScalarFunction.Substring:
                // substr takes integer positions: a bigint argument (a bigint column, or arithmetic that stays Edm.Int64)
                // would find no function (42883). A value beyond integer is then a data error (22003), as on SQL Server.
                w.Append("substr(");
                args[0](w);
                w.Append(", CAST(");
                args[1](w);
                w.Append(" AS integer) + 1");
                if (args.Length > 2)
                {
                    w.Append(", CAST(");
                    args[2](w);
                    w.Append(" AS integer)");
                }

                w.Append(')');
                break;
            case ScalarFunction.Concat:
                // || is null when either side is (concat() would treat null as empty).
                w.Append('(');
                args[0](w);
                w.Append(" || ");
                args[1](w);
                w.Append(')');
                break;
            case ScalarFunction.Year:
                Part("YEAR", false);
                break;
            case ScalarFunction.Month:
                Part("MONTH", false);
                break;
            case ScalarFunction.Day:
                Part("DAY", false);
                break;
            case ScalarFunction.Hour:
                Part("HOUR", false);
                break;
            case ScalarFunction.Minute:
                Part("MINUTE", false);
                break;
            case ScalarFunction.Second:
                Part("SECOND", true);   // EXTRACT(SECOND …) includes the fraction
                break;
            case ScalarFunction.Date:
                w.Append("CAST(");
                Temporal(w);
                w.Append(" AS date)");
                break;
            case ScalarFunction.Time:
                w.Append("CAST(");
                Temporal(w);
                w.Append(" AS time)");
                break;
            case ScalarFunction.Now:
                w.Append("now()");
                break;
            case ScalarFunction.Round or ScalarFunction.Floor or ScalarFunction.Ceiling when IsIntegral(argumentKind):
                w.Append('(');
                args[0](w);
                w.Append(')');
                break;
            case ScalarFunction.Round when argumentKind is ValueKind.Double or ValueKind.Single:
                // round(double precision) breaks ties to even; numeric rounds them away from zero, as SQL Server does.
                w.Append("CAST(round(CAST(");
                args[0](w);
                w.Append(" AS numeric)) AS double precision)");
                break;
            case ScalarFunction.Round:
                Call("round", w, args);
                break;
            case ScalarFunction.Floor:
                Call("floor", w, args);
                break;
            case ScalarFunction.Ceiling:
                Call("ceil", w, args);
                break;
            default:
                throw new NotSupportedException($"Function {scalarFunction} is not supported by the PostgreSQL dialect.");
        }
    }

    private static void Call(string name, SqlWriter w, ReadOnlySpan<Action<SqlWriter>> args)
    {
        w.Append(name).Append('(');
        for (var i = 0; i < args.Length; i++)
        {
            if (i > 0)
            {
                w.Append(", ");
            }

            args[i](w);
        }

        w.Append(')');
    }

    private static bool IsIntegral(ValueKind kind) => kind is ValueKind.Byte or ValueKind.Int16 or ValueKind.Int32 or ValueKind.Int64;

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
            case AggregateKind.Average when IsIntegral(source):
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
                w.Append(aggregate switch { AggregateKind.Sum => "SUM(", AggregateKind.Average => "AVG(", AggregateKind.Min => "MIN(", _ => "MAX(" });
                argument!(w);
                w.Append(')');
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

    public async Task<ComposedReader> ExecuteReaderAsync(ISqlSession session, IReadOnlyList<ComposedStatement> statements, ParameterScope batchScope, CancellationToken cancellationToken)
    {
        var pg = session as PostgresSession ?? throw new ArgumentException("The PostgreSQL dialect runs on a PostgresSession.", nameof(session));
        ArgumentNullException.ThrowIfNull(statements);
        if (statements.Count == 1)
        {
            var command = pg.CreateCommand(statements[0].Sql);
            foreach (var p in statements[0].Scope.Parameters)
            {
                command.Parameters.Add(p);
            }

            return new ComposedReader(await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false), command);
        }

        // Positional parameters allow one statement per command: several statements go in one NpgsqlBatch.
        var batch = new NpgsqlBatch(pg.Connection, pg.Transaction);
        if (pg.CommandTimeout is { } timeout)
        {
            batch.Timeout = timeout;
        }

        foreach (var s in statements)
        {
            var command = new NpgsqlBatchCommand(s.Sql);
            foreach (var p in s.Scope.Parameters)
            {
                command.Parameters.Add((NpgsqlParameter)p);
            }

            batch.BatchCommands.Add(command);
        }

        return new ComposedReader(await batch.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false), batch);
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

    private sealed class Scope : ParameterScope
    {
        private readonly Dictionary<SqlParam, string> _placeholders = new(ReferenceEqualityComparer.Instance);
        private readonly List<DbParameter> _parameters = [];
        private readonly List<SqlParam> _order = [];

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

            _order.Add(parameter);
            placeholder = "$" + _parameters.Count.ToString(CultureInfo.InvariantCulture);
            if (cast is not null)
            {
                placeholder = "CAST(" + placeholder + " AS " + cast + ")";
            }

            _placeholders[parameter] = placeholder;
            return placeholder;
        }

        public override IEnumerable<(string Placeholder, SqlParam Parameter)> Describe() =>
            _order.Select((p, i) => ("$" + (i + 1).ToString(CultureInfo.InvariantCulture), p));
    }
}
