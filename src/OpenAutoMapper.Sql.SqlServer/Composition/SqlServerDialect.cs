using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using OpenAutoMapper.Sql.Composition;

namespace OpenAutoMapper.Sql.SqlServer;

/// <summary>
/// The composition dialect of this provider (ADR 0004 D3): what OData's composer needs to write and run SQL here.
/// Generated <c>[Sql]</c> methods that return <c>SqlSource&lt;T&gt;</c> pass <see cref="Instance"/>.
/// [Bracketed] identifiers, OFFSET … ROWS FETCH NEXT … ROWS ONLY (needs ORDER BY), LIKE escaping with '!' and '[' escaped too,
/// named parameters typed by <see cref="SqlServerParameters.FromStoreType"/> (widened when a value doesn't fit the
/// column) and shared by all statements of one command (one round trip), COUNT_BIG and casts so aggregates have the
/// provider-neutral kinds.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class SqlServerDialect : ISqlDialect
{
    // Errors SQL Server raises for the data a composed expression meets: 8134 divide by zero; 8115, 220, 232 arithmetic
    // overflow; 517 date overflow; 536/537 invalid SUBSTRING/LEFT length; 8114, 245, 248, 241, 242 conversions.
    private static readonly int[] _dataErrors = [8134, 8115, 220, 232, 517, 536, 537, 8114, 245, 248, 241, 242];
    private static readonly string[] _cachedNames = CreateNames(64);
    private static readonly string[] _cachedPlaceholders = CreatePlaceholders(64);

    private SqlServerDialect()
    {
    }

    public static SqlServerDialect Instance { get; } = new();

    public bool PagingNeedsOrderBy => true;

    public void AppendIdentifier(StringBuilder sb, string identifier)
    {
        ArgumentNullException.ThrowIfNull(sb);
        ArgumentNullException.ThrowIfNull(identifier);
        sb.Append('[');
        if (identifier.Contains(']', StringComparison.Ordinal))
        {
            sb.Append(identifier.Replace("]", "]]", StringComparison.Ordinal));
        }
        else
        {
            sb.Append(identifier);
        }

        sb.Append(']');
    }

    public ParameterScope CreateBatchScope() => new Scope();

    // One command carries every statement, so all statements share one set of named parameters.
    public ParameterScope CreateStatementScope(ParameterScope batchScope) => batchScope;

    public void AppendPaging(SqlWriter writer, SqlParam take, SqlParam? skip)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.Append(" OFFSET ");
        if (skip is null)
        {
            writer.Append('0');
        }
        else
        {
            writer.Param(skip);
        }

        writer.Append(" ROWS FETCH NEXT ").Param(take).Append(" ROWS ONLY");
    }

    public void AppendFunction(SqlWriter writer, ScalarFunction scalarFunction, ValueKind argumentKind, ReadOnlySpan<Action<SqlWriter>> arguments)
    {
        ArgumentNullException.ThrowIfNull(writer);
        var w = writer;

        switch (scalarFunction)
        {
            case ScalarFunction.ToLower:
                w.Call("LOWER", arguments);
                break;
            case ScalarFunction.ToUpper:
                w.Call("UPPER", arguments);
                break;
            case ScalarFunction.Trim:
                w.Append("LTRIM(RTRIM(");
                arguments[0](w);
                w.Append("))");
                break;
            case ScalarFunction.Length:
                // LEN ignores trailing spaces; DATALENGTH counts them (UTF-16 code units).
                w.Append("(DATALENGTH(CAST(");
                arguments[0](w);
                w.Append(" AS nvarchar(max))) / 2)");
                break;
            case ScalarFunction.IndexOf:
                // Each argument is written once, in a derived table: a template that repeats one doubles the SQL per
                // nesting level. CHARINDEX('', x) is 0 where OData's indexof(x,'') is 0, not -1, so subtract
                // SIGN(DATALENGTH(needle)), which is 0 for '' and 1 otherwise; a null argument gives null.
                w.Append("(SELECT CHARINDEX(oa_f.n, oa_f.h) - SIGN(DATALENGTH(oa_f.n)) FROM (SELECT ");
                arguments[0](w);
                w.Append(" AS h, ");
                arguments[1](w);
                w.Append(" AS n) AS oa_f)");
                break;
            case ScalarFunction.Substring:
                // int positions, as PostgreSQL's: a bigint beyond int is an arithmetic overflow (8115) on both providers.
                w.Append("SUBSTRING(");
                arguments[0](w);
                w.Append(", CAST(");
                arguments[1](w);
                w.Append(" AS int) + 1, ");
                if (arguments.Length > 2)
                {
                    w.Append("CAST(");
                    arguments[2](w);
                    w.Append(" AS int)");
                }
                else
                {
                    w.Append("2147483647");
                }

                w.Append(')');
                break;
            case ScalarFunction.Concat:
                // + is null when either side is (CONCAT would treat null as empty); nvarchar(max) avoids truncation.
                w.Append("(CAST(");
                arguments[0](w);
                w.Append(" AS nvarchar(max)) + ");
                arguments[1](w);
                w.Append(')');
                break;
            case ScalarFunction.Year:
                AppendPart(w, "year", argumentKind, arguments[0]);
                break;
            case ScalarFunction.Month:
                AppendPart(w, "month", argumentKind, arguments[0]);
                break;
            case ScalarFunction.Day:
                AppendPart(w, "day", argumentKind, arguments[0]);
                break;
            case ScalarFunction.Hour:
                AppendPart(w, "hour", argumentKind, arguments[0]);
                break;
            case ScalarFunction.Minute:
                AppendPart(w, "minute", argumentKind, arguments[0]);
                break;
            case ScalarFunction.Second:
                AppendPart(w, "second", argumentKind, arguments[0]);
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
                w.Append("SYSDATETIMEOFFSET()");
                break;
            case ScalarFunction.LocalNow:
                // The UTC clock plus the zone's offset (seconds): datetime2(7), as SYSDATETIMEOFFSET's precision.
                w.Append("DATEADD(second, ");
                arguments[0](w);
                w.Append(", SYSUTCDATETIME())");
                break;
            case ScalarFunction.Round:
                w.Append("ROUND(");
                arguments[0](w);
                w.Append(", 0)");
                break;
            case ScalarFunction.Floor:
                w.Call("FLOOR", arguments);
                break;
            case ScalarFunction.Ceiling:
                w.Call("CEILING", arguments);
                break;
            default:
                throw new NotSupportedException($"Function {scalarFunction} is not supported by the SQL Server dialect.");
        }
    }

    // Date parts of a datetimeoffset are taken in UTC, as PostgreSQL returns timestamptz.
    private static void AppendTemporal(SqlWriter w, ValueKind argumentKind, Action<SqlWriter> arg)
    {
        if (argumentKind == ValueKind.DateTimeOffset)
        {
            w.Append("SWITCHOFFSET(");
            arg(w);
            w.Append(", '+00:00')");
        }
        else
        {
            arg(w);
        }
    }

    private static void AppendPart(SqlWriter w, string part, ValueKind argumentKind, Action<SqlWriter> arg)
    {
        w.Append("DATEPART(").Append(part).Append(", ");
        AppendTemporal(w, argumentKind, arg);
        w.Append(')');
    }

    public void AppendAggregate(SqlWriter writer, AggregateKind aggregate, ValueKind source, Action<SqlWriter>? argument)
    {
        ArgumentNullException.ThrowIfNull(writer);
        var w = writer;
        switch (aggregate)
        {
            case AggregateKind.Count:
                w.Append("COUNT_BIG(*)");   // COUNT is int
                return;
            case AggregateKind.CountDistinct:
                w.Append("COUNT_BIG(DISTINCT ");
                argument!(w);
                w.Append(')');
                return;
            case AggregateKind.Sum when ValueKinds.IsIntegral(source):
                w.Append("SUM(CAST(");   // SUM(int) is int and overflows
                argument!(w);
                w.Append(" AS bigint))");
                return;
            case AggregateKind.Average when ValueKinds.IsIntegral(source):
                w.Append("AVG(CAST(");   // AVG(int) truncates to int
                argument!(w);
                w.Append(" AS float))");
                return;
            case AggregateKind.Sum or AggregateKind.Average when source == ValueKind.Single:
                w.Append(aggregate == AggregateKind.Sum ? "CAST(SUM(" : "CAST(AVG(");   // SUM/AVG(real) are float
                argument!(w);
                w.Append(") AS real)");
                return;
            default:
                w.Call(aggregate switch { AggregateKind.Sum => "SUM", AggregateKind.Average => "AVG", AggregateKind.Min => "MIN", _ => "MAX" }, [argument!]);
                return;
        }
    }

    // SQL Server already sorts NULLs first ascending and last descending, as OData does.
    public void AppendNullOrdering(StringBuilder sb, bool descending, bool nullable)
    {
    }

    public string Constant(bool value) => value ? "1=1" : "1=0";

    public Task<ComposedReader> ExecuteReaderAsync(ISqlSession session, IReadOnlyList<ComposedStatement> statements, ParameterScope batchScope, CancellationToken cancellationToken) =>
        ExecuteReaderAsync(session, statements, batchScope, CommandBehavior.Default, cancellationToken);

    public async Task<ComposedReader> ExecuteReaderAsync(ISqlSession session, IReadOnlyList<ComposedStatement> statements, ParameterScope batchScope, CommandBehavior behavior, CancellationToken cancellationToken)
    {
        var ms = session as SqlServerSession ?? throw new ArgumentException("The SQL Server dialect runs on a SqlServerSession.", nameof(session));
        ArgumentNullException.ThrowIfNull(statements);
        ArgumentNullException.ThrowIfNull(batchScope);
        string sql;
        if (statements.Count == 1)
        {
            sql = statements[0].Sql;
        }
        else
        {
            var sb = new StringBuilder();
            for (var i = 0; i < statements.Count; i++)
            {
                if (i > 0)
                {
                    sb.Append(";\n");
                }

                sb.Append(statements[i].Sql);
            }

            sb.Append(';');
            sql = sb.ToString();
        }

        var command = ms.CreateCommand(sql);
        try
        {
            var parameters = batchScope.Parameters;
            for (var i = 0; i < parameters.Count; i++)
            {
                command.Parameters.Add(parameters[i]);
            }

            return new ComposedReader(await command.ExecuteReaderAsync(statements.Count == 1 ? behavior : CommandBehavior.Default, cancellationToken).ConfigureAwait(false), command);
        }
        catch
        {
            await command.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public bool IsDataError(DbException exception) =>
        exception is SqlException e && Array.IndexOf(_dataErrors, e.Number) >= 0;

    /// <summary>SqlClient's command timeout (-2) or SQL Server's lock timeout (1222); a cancelled token is not.</summary>
    public bool IsTimeout(DbException exception) => exception is SqlException { Number: -2 or 1222 };

    /// <summary>
    /// SqlClient's connect timeout is a SqlException -2 or 258 (WAIT_TIMEOUT). Its pool timeout ("Timeout expired. The
    /// timeout period elapsed prior to obtaining a connection from the pool") is a plain InvalidOperationException with a
    /// localized message, so it is told from a configuration error (also an InvalidOperationException, at once) by the
    /// wait: the pool gives up after the connection's ConnectTimeout, measured by its own timer, so with a margin (90%).
    /// </summary>
    public bool IsOpenTimeout(Exception exception, DbConnection connection, TimeSpan waited) =>
        exception is SqlException { Number: -2 or 258 }
        || (exception is InvalidOperationException && connection.ConnectionTimeout > 0 && waited >= TimeSpan.FromSeconds(connection.ConnectionTimeout * 0.9));

    private sealed class Scope : ParameterScope
    {
        private readonly Dictionary<SqlParam, string> _names = new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<string> _used = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<DbParameter> _parameters = [];
        private int _next;

        public override IReadOnlyList<DbParameter> Parameters => _parameters;

        public override string Placeholder(SqlParam parameter)
        {
            if (_names.TryGetValue(parameter, out var name))
            {
                return name;
            }

            // The base query's own names first (@tenantId); a second source with the same name gets @tenantId2.
            var stem = parameter.Name;
            string candidate;
            if (stem is null)
            {
                var n = ++_next;
                candidate = n <= _cachedNames.Length ? _cachedNames[n - 1] : "p" + n.ToString(CultureInfo.InvariantCulture);
                while (!_used.Add(candidate))
                {
                    n = ++_next;
                    candidate = n <= _cachedNames.Length ? _cachedNames[n - 1] : "p" + n.ToString(CultureInfo.InvariantCulture);
                }

                name = n <= _cachedPlaceholders.Length && ReferenceEquals(candidate, _cachedNames[n - 1])
                    ? _cachedPlaceholders[n - 1]
                    : "@" + candidate;
            }
            else
            {
                candidate = stem;
                for (var i = 2; !_used.Add(candidate); i++)
                {
                    candidate = stem + i.ToString(CultureInfo.InvariantCulture);
                }

                name = "@" + candidate;
            }

            _names[parameter] = name;
            if (parameter.IsBaseParameter)
            {
                var p = parameter.CreateBaseParameter();
                p.ParameterName = name;
                _parameters.Add(p);
                Registered(name, parameter);
            }
            else
            {
                // SQL Server has no infinite real (8023): a single beyond its range travels as float.
                var value = parameter.Value is { Kind: ValueKind.Single } single && !float.IsFinite((float)single.Dbl) ? SqlValue.Of(single.Dbl) : parameter.Value;
                var storeType = StoreTypeFor(value, parameter.StoreType);
                _parameters.Add(SqlServerParameters.FromStoreType(name, storeType, Box(value)));
                if (RecordDescriptions)
                {
                    Registered(name, new SqlParam(value, storeType));   // for logs: the type actually sent
                }
            }

            return name;
        }
    }

    private static string[] CreateNames(int count)
    {
        var list = new string[count];
        for (var i = 0; i < count; i++)
        {
            list[i] = "p" + (i + 1).ToString(CultureInfo.InvariantCulture);
        }

        return list;
    }

    private static string[] CreatePlaceholders(int count)
    {
        var list = new string[count];
        for (var i = 0; i < count; i++)
        {
            list[i] = "@p" + (i + 1).ToString(CultureInfo.InvariantCulture);
        }

        return list;
    }

    /// <summary>
    /// The column's store type when the value fits it exactly; otherwise a type that holds the value. A literal with
    /// more decimals than the column, beyond its integer range, outside datetime's range, or with characters a varchar
    /// can't hold would otherwise be rounded, overflow or be converted inside SqlClient.
    /// </summary>
    internal static string StoreTypeFor(SqlParam p) => StoreTypeFor(p.Value, p.StoreType);

    private static string StoreTypeFor(SqlValue v, string? storeType)
    {
        if (storeType is { } st && SqlServerStoreType.TryParse(st, out var t) && Fits(v, t))
        {
            return st;
        }

        return v.Kind switch
        {
            ValueKind.Boolean => "bit",
            ValueKind.Byte => "tinyint",
            ValueKind.Int16 => "smallint",
            ValueKind.Int32 => "int",
            ValueKind.Int64 => "bigint",
            ValueKind.Single => "real",
            ValueKind.Double => "float",
            ValueKind.Decimal => "decimal(38," + v.Dec.Scale.ToString(CultureInfo.InvariantCulture) + ")",
            ValueKind.String => "nvarchar(4000)",
            ValueKind.Guid => "uniqueidentifier",
            ValueKind.DateTimeOffset => "datetimeoffset(7)",
            ValueKind.DateTime => "datetime2(7)",
            ValueKind.DateOnly => "date",
            ValueKind.TimeOnly => "time(7)",
            _ => throw new ArgumentOutOfRangeException(nameof(v), v.Kind, "Unsupported value kind."),
        };
    }

    private static bool Fits(SqlValue v, SqlServerStoreType t) => v.Kind switch
    {
        ValueKind.Boolean => t.Type == SqlDbType.Bit,
        ValueKind.Byte or ValueKind.Int16 or ValueKind.Int32 or ValueKind.Int64 => t.Type switch
        {
            SqlDbType.TinyInt => v.I64 is >= byte.MinValue and <= byte.MaxValue,
            SqlDbType.SmallInt => v.I64 is >= short.MinValue and <= short.MaxValue,
            SqlDbType.Int => v.I64 is >= int.MinValue and <= int.MaxValue,
            SqlDbType.BigInt => true,
            _ => false,
        },
        ValueKind.Decimal => t.Type == SqlDbType.Decimal && v.Dec.Scale <= t.Scale && IntegerDigits(v.Dec) <= t.Precision - t.Scale,
        ValueKind.Single => t.Type is SqlDbType.Real or SqlDbType.Float && float.IsFinite((float)v.Dbl),
        ValueKind.Double => t.Type == SqlDbType.Float && double.IsFinite(v.Dbl),
        ValueKind.String => t.Type == SqlDbType.NVarChar
            || (t.Type == SqlDbType.NChar && v.Str!.Length <= 4000)
            || (t.Type == SqlDbType.VarChar && IsAscii(v.Str!))
            || (t.Type == SqlDbType.Char && v.Str!.Length <= 8000 && IsAscii(v.Str!)),
        ValueKind.Guid => t.Type == SqlDbType.UniqueIdentifier,
        // A temporal value fits when the column's scale holds its fraction exactly (else SqlClient would round it).
        ValueKind.DateTimeOffset => t.Type == SqlDbType.DateTimeOffset && HoldsFraction(v.Time.Ticks, t.Scale),
        ValueKind.DateTime => t.Type switch
        {
            SqlDbType.DateTime2 => HoldsFraction(v.DateTime.Ticks, t.Scale),
            SqlDbType.DateTime => v.DateTime >= new DateTime(1753, 1, 1) && v.DateTime.Ticks % TimeSpan.TicksPerSecond == 0,
            SqlDbType.SmallDateTime => v.DateTime >= new DateTime(1900, 1, 1) && v.DateTime < new DateTime(2079, 6, 7) && v.DateTime.Ticks % TimeSpan.TicksPerMinute == 0,
            _ => false,
        },
        ValueKind.DateOnly => t.Type == SqlDbType.Date,
        ValueKind.TimeOnly => t.Type == SqlDbType.Time && HoldsFraction(v.TimeOnly.Ticks, t.Scale),
        _ => false,
    };

    private static bool HoldsFraction(long ticks, byte scale)
    {
        var unit = 1L;
        for (var i = scale; i < 7; i++)
        {
            unit *= 10;
        }

        return ticks % unit == 0;
    }

    private static bool IsAscii(string s)
    {
        foreach (var c in s)
        {
            if (c > '\u007f')
            {
                return false;
            }
        }

        return true;
    }

    private static int IntegerDigits(decimal d)
    {
        var n = Math.Abs(decimal.Truncate(d));
        var digits = 0;
        while (n >= 1)
        {
            n = decimal.Truncate(n / 10);
            digits++;
        }

        return digits;
    }

    private static object Box(SqlValue v) => v.Kind switch
    {
        ValueKind.Boolean => v.Boolean,
        ValueKind.Byte => (byte)v.I64,
        ValueKind.Int16 => (short)v.I64,
        ValueKind.Int32 => (int)v.I64,
        ValueKind.Int64 => v.I64,
        ValueKind.Single => (float)v.Dbl,
        ValueKind.Double => v.Dbl,
        ValueKind.Decimal => v.Dec,
        ValueKind.String => v.Str!,
        ValueKind.Guid => v.Uuid,
        ValueKind.DateTimeOffset => v.Time,
        ValueKind.DateTime => v.DateTime,
        ValueKind.DateOnly => v.DateOnly,
        ValueKind.TimeOnly => v.TimeOnly,
        _ => throw new ArgumentOutOfRangeException(nameof(v), v.Kind, "Unsupported value kind."),
    };
}
