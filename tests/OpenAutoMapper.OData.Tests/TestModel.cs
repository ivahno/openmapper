using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging;
using Npgsql;
using OpenAutoMapper.OData.Composition;
using OpenAutoMapper.Sql;
using OpenAutoMapper.Sql.Composition;
using OpenAutoMapper.Sql.Postgres;
using OpenAutoMapper.Sql.SqlServer;

namespace OpenAutoMapper.OData.Tests;

// The base queries (SqlSource<T>) of the test view models (Model.cs), hand-made for both dialects, and the fakes the
// tests run them on.

/// <summary>
/// Base queries for both dialects, with the store types each provider's generator records. Orders, lines and customers
/// are filtered by <paramref name="tenant"/>, as a service's entity sets would be by the user's tenant.
/// </summary>
internal sealed class Sources(ISqlSession session, ISqlDialect dialect, int tenant = 1)
{
    private static readonly (string Member, string Column, string Pg, string Ms, bool Nullable)[] _orderColumns =
    [
        ("Id", "id", "integer", "int", false),
        ("Name", "name", "character varying", "nvarchar(100)", false),
        ("Total", "total", "numeric", "decimal(12,2)", false),
        ("Status", "status", "integer", "int", false),
        ("Flags", "flags", "smallint", "smallint", false),
        ("Note", "note", "character varying", "nvarchar(200)", true),
        ("Created", "created_at", "timestamp with time zone", "datetimeoffset(7)", false),
        ("Day", "day", "date", "date", true),
        ("At", "at_time", "time without time zone", "time(7)", true),
        ("Ratio", "ratio", "double precision", "float", true),
        ("Score", "score", "real", "real", true),
        ("Uid", "uid", "uuid", "uniqueidentifier", false),
        ("Active", "active", "boolean", "bit", true),
        ("Stamp", "stamp", "timestamp without time zone", "datetime2(7)", true),
        ("Small", "small", "smallint", "tinyint", false),
        ("Big", "big", "bigint", "bigint", false),
        ("CustomerId", "customer_id", "integer", "int", true),
    ];

    public static Sources Postgres { get; } = new(new FakeSession(), PostgresDialect.Instance);

    public static Sources SqlServer { get; } = new(new FakeSession(), SqlServerDialect.Instance);

    public ISqlSession Session { get; } = session;

    public ISqlDialect Dialect { get; } = dialect;

    private bool IsPostgres => Dialect is PostgresDialect or CannedDialect { Inner: PostgresDialect };

    private string Table(string name) => IsPostgres ? name : "dbo." + name;

    private SqlParam Tenant() => IsPostgres
        ? new SqlParam("tenantId", () => new NpgsqlParameter<int> { TypedValue = tenant })
        : new SqlParam("tenantId", () => SqlServerParameters.Int("@tenantId", tenant));

    /// <param name="stampStoreType">Another store type for Stamp's column (a DateTime member over timestamptz).</param>
    public SqlSource<TOrder> Orders(bool unknownTypes = false, string? stampStoreType = null)
    {
        var columns = _orderColumns.Select(c => new SqlSourceColumn(
            c.Member,
            c.Column,
            unknownTypes ? "" : c.Member == "Stamp" && stampStoreType is not null ? stampStoreType : IsPostgres ? c.Pg : c.Ms,
            unknownTypes || c.Nullable)).ToArray();
        var select = "SELECT " + string.Join(", ", _orderColumns.Select(c => "o." + c.Column));
        var sql = new SqlTemplate([select + " FROM " + Table("orders") + " o WHERE o.tenant_id = ", ""], [0]);
        var description = new SqlSourceDescription("Test.Data.Orders", sql, columns);
        return new SqlSource<TOrder>(Session, Dialect, description, [Tenant()]);
    }

    public SqlSource<TLine> Lines()
    {
        SqlSourceColumn[] columns =
        [
            new("Id", "id", IsPostgres ? "integer" : "int", false),
            new("OrderId", "order_id", IsPostgres ? "integer" : "int", false),
            new("Qty", "qty", IsPostgres ? "integer" : "int", false),
            new("ProductId", "product_id", "bigint", false),
        ];
        var sql = new SqlTemplate(["SELECT l.id, l.order_id, l.qty, l.product_id FROM " + Table("lines") + " l WHERE l.tenant_id = ", ""], [0]);
        return new SqlSource<TLine>(Session, Dialect, new SqlSourceDescription("Test.Data.Lines", sql, columns), [Tenant()]);
    }

    public SqlSource<TProduct> Products() =>
        new(Session, Dialect, new SqlSourceDescription("Test.Data.Products",
            new SqlTemplate(["SELECT p.id, p.name FROM " + Table("products") + " p"], []),
            [new("Id", "id", "bigint", false), new("Name", "name", IsPostgres ? "character varying" : "nvarchar(100)", false)]), []);

    public SqlSource<TShipment> Shipments() =>
        new(Session, Dialect, new SqlSourceDescription("Test.Data.Shipments",
            new SqlTemplate(["SELECT s.id, s.order_id, s.at FROM " + Table("shipments") + " s"], []),
            [new("Id", "id", IsPostgres ? "integer" : "int", false), new("OrderId", "order_id", IsPostgres ? "integer" : "int", false),
                new("At", "at", IsPostgres ? "timestamp without time zone" : "datetime2(7)", false)]), []);

    public SqlSource<TCustomer> Customers() =>
        new(Session, Dialect, new SqlSourceDescription("Test.Data.Customers",
            new SqlTemplate(["SELECT c.id, c.name FROM " + Table("customers") + " c WHERE c.tenant_id = ", ""], [0]),
            [new("Id", "id", IsPostgres ? "integer" : "int", false), new("Name", "name", IsPostgres ? "character varying" : "nvarchar(100)", false)]), [Tenant()]);

    /// <summary>Orders as a service composes them: each navigation reads the source of its target type.</summary>
    public ODataSqlQuery<TOrder> All(ParsedQuery<TOrder> q, SqlSource<TOrder>? orders = null) => q.ApplyTo(orders ?? Orders(), Navigation);

    /// <summary>The source of a navigation's target type, as an OData service would map it.</summary>
    public NavigationSource Navigation(ODataEntityType target) => target.Name switch
    {
        nameof(TOrder) => NavigationSource.Of(Orders()),
        nameof(TLine) => NavigationSource.Of(Lines()),
        nameof(TCustomer) => NavigationSource.Of(Customers()),
        nameof(TProduct) => NavigationSource.Of(Products()),
        _ => throw new InvalidOperationException("No source for " + target.FullName),
    };
}

/// <summary>A session whose connection is always open and runs nothing (the canned dialect answers instead).</summary>
public sealed class FakeSession : ISqlSession
{
    public DbConnection Connection { get; } = new FakeConnection();

    public DbTransaction? Transaction => null;

    public int? CommandTimeout => null;

    public DbCommand CreateCommand(string sql) => throw new NotSupportedException("The fake session runs no commands.");
}

/// <summary>A session whose closed connection fails to open with <paramref name="failure"/>.</summary>
public sealed class ClosedSession(Exception failure) : ISqlSession
{
    public DbConnection Connection { get; } = new FailingConnection(failure);

    public DbTransaction? Transaction => null;

    public int? CommandTimeout => null;

    public DbCommand CreateCommand(string sql) => throw new NotSupportedException("The closed session runs no commands.");
}

[SuppressMessage("Design", "CA1063:Implement IDisposable correctly", Justification = "Nothing to dispose.")]
internal sealed class FailingConnection(Exception failure) : DbConnection
{
    [AllowNull]
    public override string ConnectionString { get; set; } = "";

    public override string Database => "fake";

    public override string DataSource => "fake";

    public override string ServerVersion => "0";

    public override ConnectionState State => ConnectionState.Closed;

    public override void ChangeDatabase(string databaseName)
    {
    }

    public override void Close()
    {
    }

    public override void Open() => throw failure;

    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotSupportedException();

    protected override DbCommand CreateDbCommand() => throw new NotSupportedException();
}

[SuppressMessage("Design", "CA1063:Implement IDisposable correctly", Justification = "Nothing to dispose.")]
internal sealed class FakeConnection : DbConnection
{
    [AllowNull]
    public override string ConnectionString { get; set; } = "";

    public override string Database => "fake";

    public override string DataSource => "fake";

    public override string ServerVersion => "0";

    public override ConnectionState State => ConnectionState.Open;

    public override void ChangeDatabase(string databaseName)
    {
    }

    public override void Close()
    {
    }

    public override void Open()
    {
    }

    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotSupportedException();

    protected override DbCommand CreateDbCommand() => throw new NotSupportedException();
}

/// <summary>A dialect that writes SQL like <paramref name="inner"/> but answers each round trip with canned result sets.</summary>
internal sealed class CannedDialect(ISqlDialect inner, Func<IReadOnlyList<ComposedStatement>, DataTable[]> results) : ISqlDialect
{
    public List<IReadOnlyList<ComposedStatement>> Executed { get; } = [];

    public List<CancellationToken> Tokens { get; } = [];

    /// <summary>Wraps each reader (a reader that fails partway, say).</summary>
    public Func<DbDataReader, DbDataReader>? Wrap { get; set; }

    /// <summary>The behavior each single-statement read asked for (the readers here don't enforce it; SqlClient and Npgsql do).</summary>
    public List<CommandBehavior> Behaviors { get; } = [];

    public ISqlDialect Inner => inner;

    public bool PagingNeedsOrderBy => inner.PagingNeedsOrderBy;

    public void AppendIdentifier(System.Text.StringBuilder sb, string identifier) => inner.AppendIdentifier(sb, identifier);

    public ParameterScope CreateBatchScope() => inner.CreateBatchScope();

    public ParameterScope CreateStatementScope(ParameterScope batchScope) => inner.CreateStatementScope(batchScope);

    public void AppendPaging(SqlWriter writer, SqlParam take, SqlParam? skip) => inner.AppendPaging(writer, take, skip);

    public void AppendFunction(SqlWriter writer, ScalarFunction scalarFunction, ValueKind argumentKind, ReadOnlySpan<Action<SqlWriter>> arguments) =>
        inner.AppendFunction(writer, scalarFunction, argumentKind, arguments);

    public void AppendAggregate(SqlWriter writer, AggregateKind aggregate, ValueKind source, Action<SqlWriter>? argument) =>
        inner.AppendAggregate(writer, aggregate, source, argument);

    public void AppendNullOrdering(System.Text.StringBuilder sb, bool descending, bool nullable) => inner.AppendNullOrdering(sb, descending, nullable);

    public string Constant(bool value) => inner.Constant(value);

    public Task<ComposedReader> ExecuteReaderAsync(ISqlSession session, IReadOnlyList<ComposedStatement> statements, ParameterScope batchScope, CancellationToken cancellationToken)
    {
        Executed.Add(statements);
        Tokens.Add(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        DbDataReader reader = new DataTableReader(results(statements));
        return Task.FromResult(new ComposedReader(Wrap?.Invoke(reader) ?? reader, new NoOwner()));
    }

    public Task<ComposedReader> ExecuteReaderAsync(ISqlSession session, IReadOnlyList<ComposedStatement> statements, ParameterScope batchScope, CommandBehavior behavior, CancellationToken cancellationToken)
    {
        Behaviors.Add(behavior);
        return ExecuteReaderAsync(session, statements, batchScope, cancellationToken);
    }

    public bool IsDataError(DbException exception) => exception is FakeDataError;

    public bool IsTimeout(DbException exception) => exception is FakeTimeout;

    public bool IsOpenTimeout(Exception exception, DbConnection connection, TimeSpan waited) => inner.IsOpenTimeout(exception, connection, waited);

    private sealed class NoOwner : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => default;
    }
}

/// <summary>What a dialect classifies as a data error (division by zero and the like).</summary>
public sealed class FakeDataError : DbException
{
    public FakeDataError()
        : base("division by zero")
    {
    }

    public FakeDataError(string message)
        : base(message)
    {
    }

    public FakeDataError(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>What a dialect classifies as a command timeout.</summary>
public sealed class FakeTimeout : DbException
{
    public FakeTimeout()
        : base("Execution Timeout Expired.")
    {
    }

    public FakeTimeout(string message)
        : base(message)
    {
    }

    public FakeTimeout(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>Captures log entries (Information and above) into <paramref name="entries"/>.</summary>
internal sealed class ListLogger(List<(LogLevel Level, string Message, Exception? Exception)> entries) : ILoggerProvider, ILogger
{
    public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = entries;

    public ILogger CreateLogger(string categoryName) => this;

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (Entries)
        {
            Entries.Add((logLevel, formatter(state, exception), exception));
        }
    }

    public void Dispose()
    {
    }
}

/// <summary>Builds result sets.</summary>
internal static class Table
{
    public static DataTable Of(string[] columns, Type[] types, params object?[][] rows)
    {
        var t = new DataTable();
        for (var i = 0; i < columns.Length; i++)
        {
            t.Columns.Add(columns[i], types[i]);
        }

        foreach (var row in rows)
        {
            t.Rows.Add(row.Select(v => v ?? DBNull.Value).ToArray());
        }

        return t;
    }

    public static DataTable Count(long n) => Of(["count"], [typeof(long)], [n]);
}

/// <summary>A parsed request, as the service's endpoint holds it before it builds the base query.</summary>
internal sealed record ParsedQuery<T>(Language.ODataQueryPlan Plan, ODataRequestInfo Request)
    where T : IODataEntity<T>
{
    public ODataSqlQuery<T> ApplyTo(SqlSource<T> source, Func<ODataEntityType, NavigationSource> navigations) => new(Plan, Request, source, navigations);
}

/// <summary>Composition entry points for tests.</summary>
internal static class Composer
{
    public static ParsedQuery<T> Query<T>(string query, Language.ODataRequestKind kind = Language.ODataRequestKind.Collection, string? key = null, ODataLimits? limits = null, TimeZoneInfo? zone = null)
        where T : IODataEntity<T>
    {
        limits ??= ODataLimits.Default;
        var raw = new List<KeyValuePair<string, string>>();
        foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=', StringComparison.Ordinal);
            raw.Add(new(eq < 0 ? part : part[..eq], eq < 0 ? "" : part[(eq + 1)..]));
        }

        return new(ODataSqlQuery<T>.Parse(raw, kind, key, limits, zone is null ? null : ODataTimeZone.From(zone, nameof(zone))), new ODataRequestInfo
        {
            ServiceRoot = "http://host/odata",
            EntitySet = "Orders",
            RequestUrl = "http://host/odata/Orders",
            RawQuery = raw,
            PageSize = limits.PageSize,
        });
    }

    /// <summary>A query over <paramref name="source"/> alone: no navigation of the request may be read.</summary>
    public static ODataSqlQuery<T> ApplyTo<T>(this ParsedQuery<T> query, SqlSource<T> source)
        where T : IODataEntity<T> =>
        query.ApplyTo(source, target => throw new InvalidOperationException("No source for " + target.FullName));

    /// <summary>The composed statements of one request, joined, and the parameters with their values.</summary>
    public static (string Sql, List<(string Placeholder, SqlParam Parameter)> Parameters) Sql<T>(ODataSqlQuery<T> query, int pageSize = 100)
        where T : IODataEntity<T>
    {
        // As the executor: at most the page size, and one row more when a next page may exist.
        var limit = query.Plan.Top ?? int.MaxValue;
        var take = query.Plan.Kind == Language.ODataRequestKind.Entity ? 1 : Math.Min(limit, pageSize);
        var batch = query.Compose(take, limit > take && query.Plan.Kind == Language.ODataRequestKind.Collection);
        var parameters = new List<(string, SqlParam)>();
        foreach (var s in batch.Statements)
        {
            foreach (var p in s.Scope.Describe())
            {
                if (!parameters.Exists(x => x.Item1 == p.Placeholder && ReferenceEquals(x.Item2, p.Parameter)))
                {
                    parameters.Add(p);
                }
            }
        }

        return (string.Join(";\n", batch.Statements.Select(s => s.Sql)), parameters);
    }
}
