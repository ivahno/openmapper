using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Npgsql;
using OpenAutoMapper.OData.Json;
using OpenAutoMapper.Sql;
using OpenAutoMapper.Sql.Composition;
using OpenAutoMapper.Sql.Postgres;
using OpenAutoMapper.Sql.SqlServer;

namespace OpenAutoMapper.OData.Tests;

// Hand-written stand-ins for generated code (IODataEntity<T>) and base queries (SqlSource<T>), shaped like the sample's,
// with one member of every value kind.

public enum TStatus
{
    New,
    Paid,
    Shipped,
    Cancelled,
}

[Flags]
[SuppressMessage("Design", "CA1028:Enum storage should be Int32", Justification = "An Int16 flags enum on purpose.")]
public enum TTags : short
{
    None = 0,
    Gift = 1,
    Express = 2,
    Fragile = 4,
}

internal static class Gen
{
    public const string Ns = "Test";

    public static readonly ODataEnumType Status = new(Ns, "TStatus", ["New", "Paid", "Shipped", "Cancelled"], [0, 1, 2, 3],
        "<EnumType Name=\"TStatus\" UnderlyingType=\"Edm.Int32\"><Member Name=\"New\" Value=\"0\"/><Member Name=\"Paid\" Value=\"1\"/><Member Name=\"Shipped\" Value=\"2\"/><Member Name=\"Cancelled\" Value=\"3\"/></EnumType>\n");

    public static readonly ODataEnumType Flags = new(Ns, "TTags", ["None", "Gift", "Express", "Fragile"], [0, 1, 2, 4],
        "<EnumType Name=\"TTags\" UnderlyingType=\"Edm.Int16\" IsFlags=\"true\"><Member Name=\"None\" Value=\"0\"/><Member Name=\"Gift\" Value=\"1\"/><Member Name=\"Express\" Value=\"2\"/><Member Name=\"Fragile\" Value=\"4\"/></EnumType>\n");

    /// <summary>Writes the selected members generically (generated code is straight-line; the output is the same).</summary>
    public static void Write(ODataMember[] members, Utf8JsonWriter w, DbDataReader r, ReadOnlySpan<int> o)
    {
        foreach (var m in members)
        {
            var i = o[m.Index];
            if (i < 0)
            {
                continue;
            }

            w.WritePropertyName(m.JsonName);
            ODataJson.WriteValue(w, r, i, m.Kind, m.Enum, m.Enum is not null && r.GetFieldType(i) == typeof(string));
        }
    }

    public static string Csdl(string name, ODataMember[] members, string extra = "") =>
        $"<EntityType Name=\"{name}\"><Key><PropertyRef Name=\"Id\"/></Key>"
        + string.Concat(members.Select(m => $"<Property Name=\"{m.Name}\" Type=\"{m.EdmType}\"{(m.Nullable ? "" : " Nullable=\"false\"")}/>"))
        + extra + "</EntityType>\n";
}

public sealed class TOrder : IODataEntity<TOrder>
{
    private static readonly ODataMember[] _members =
    [
        new(0, "Id", "Id", ValueKind.Int32, false),
        new(1, "Name", "Name", ValueKind.String, false),
        new(2, "Total", "Total", ValueKind.Decimal, false),
        new(3, "Status", "Status", ValueKind.Int32, false, Gen.Status),
        new(4, "Flags", "Flags", ValueKind.Int16, false, Gen.Flags),
        new(5, "Note", "Note", ValueKind.String, true),
        new(6, "Created", "Created", ValueKind.DateTimeOffset, false),
        new(7, "Day", "Day", ValueKind.DateOnly, true),
        new(8, "At", "At", ValueKind.TimeOnly, true),
        new(9, "Ratio", "Ratio", ValueKind.Double, true),
        new(10, "Score", "Score", ValueKind.Single, true),
        new(11, "Uid", "Uid", ValueKind.Guid, false),
        new(12, "Active", "Active", ValueKind.Boolean, true),
        new(13, "Stamp", "Stamp", ValueKind.DateTime, true),
        new(14, "Small", "Small", ValueKind.Byte, false),
        new(15, "Big", "Big", ValueKind.Int64, false),
        new(16, "CustomerId", "CustomerId", ValueKind.Int32, true),
    ];

    public int Id { get; init; }

    public string Name { get; init; } = "";

    public decimal Total { get; init; }

    public int? CustomerId { get; init; }

    public List<TLine> Lines { get; init; } = [];

    public TCustomer? Customer { get; init; }

    public static ODataEntityType EntityType { get; } = new(Gen.Ns, "TOrder", _members, [0],
    [
        new ODataNavigation("Lines", nameof(Lines), true, static () => TLine.EntityType),
        new ODataNavigation("Customer", nameof(Customer), false, static () => TCustomer.EntityType),
    ], [Gen.Status, Gen.Flags], Gen.Csdl("TOrder", _members,
        "<NavigationProperty Name=\"Lines\" Type=\"Collection(Test.TLine)\"/><NavigationProperty Name=\"Customer\" Type=\"Test.TCustomer\"/>"));

    public static void WriteSelected(Utf8JsonWriter writer, DbDataReader reader, ReadOnlySpan<int> ordinals) => Gen.Write(_members, writer, reader, ordinals);

    public static TOrder Read(DbDataReader reader, ReadOnlySpan<int> ordinals) => new()
    {
        Id = ordinals[0] >= 0 ? reader.GetInt32(ordinals[0]) : 0,
        Name = ordinals[1] >= 0 ? reader.GetString(ordinals[1]) : "",
        Total = ordinals[2] >= 0 ? reader.GetDecimal(ordinals[2]) : 0,
    };
}

public sealed class TLine : IODataEntity<TLine>
{
    private static readonly ODataMember[] _members =
    [
        new(0, "Id", "Id", ValueKind.Int32, false),
        new(1, "OrderId", "OrderId", ValueKind.Int32, false),
        new(2, "Qty", "Qty", ValueKind.Int32, false),
        new(3, "ProductId", "ProductId", ValueKind.Int64, false),
    ];

    public int OrderId { get; init; }

    public long ProductId { get; init; }

    public TProduct? Product { get; init; }

    public static ODataEntityType EntityType { get; } = new(Gen.Ns, "TLine", _members, [0],
        [new ODataNavigation("Product", nameof(Product), false, static () => TProduct.EntityType)], [],
        Gen.Csdl("TLine", _members, "<NavigationProperty Name=\"Product\" Type=\"Test.TProduct\"/>"));

    public static void WriteSelected(Utf8JsonWriter writer, DbDataReader reader, ReadOnlySpan<int> ordinals) => Gen.Write(_members, writer, reader, ordinals);

    public static TLine Read(DbDataReader reader, ReadOnlySpan<int> ordinals) => new();
}

public sealed class TProduct : IODataEntity<TProduct>
{
    private static readonly ODataMember[] _members =
    [
        new(0, "Id", "Id", ValueKind.Int64, false),
        new(1, "Name", "Name", ValueKind.String, false),
    ];

    public long Id { get; init; }

    public static ODataEntityType EntityType { get; } = new(Gen.Ns, "TProduct", _members, [0], [], [], Gen.Csdl("TProduct", _members));

    public static void WriteSelected(Utf8JsonWriter writer, DbDataReader reader, ReadOnlySpan<int> ordinals) => Gen.Write(_members, writer, reader, ordinals);

    public static TProduct Read(DbDataReader reader, ReadOnlySpan<int> ordinals) => new();
}

public sealed class TCustomer : IODataEntity<TCustomer>
{
    private static readonly ODataMember[] _members =
    [
        new(0, "Id", "Id", ValueKind.Int32, false),
        new(1, "Name", "Name", ValueKind.String, false),
    ];

    public int Id { get; init; }

    public List<TOrder> Orders { get; init; } = [];

    public static ODataEntityType EntityType { get; } = new(Gen.Ns, "TCustomer", _members, [0],
        [new ODataNavigation("Orders", nameof(Orders), true, static () => TOrder.EntityType)], [],
        Gen.Csdl("TCustomer", _members, "<NavigationProperty Name=\"Orders\" Type=\"Collection(Test.TOrder)\"/>"));

    public static void WriteSelected(Utf8JsonWriter writer, DbDataReader reader, ReadOnlySpan<int> ordinals) => Gen.Write(_members, writer, reader, ordinals);

    public static TCustomer Read(DbDataReader reader, ReadOnlySpan<int> ordinals) => new();
}

/// <summary>Base queries for both dialects, with the store types each provider's generator records.</summary>
internal sealed class Sources(ISqlSession session, ISqlDialect dialect)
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

    private bool IsPostgres => Dialect.Name == "postgres";

    private string Table(string name) => IsPostgres ? name : "dbo." + name;

    private SqlParam Tenant() => IsPostgres
        ? new SqlParam("tenantId", () => new NpgsqlParameter<int> { TypedValue = 1 })
        : new SqlParam("tenantId", () => SqlServerParameters.Int("@tenantId", 1));

    public SqlSource<TOrder> Orders(bool textStatus = false, bool withCte = false, bool unknownTypes = false)
    {
        var columns = _orderColumns.Select(c => new SqlColumn(
            c.Member,
            c.Column,
            unknownTypes ? "" : c.Member == "Status" && textStatus ? (IsPostgres ? "character varying" : "varchar(20)") : IsPostgres ? c.Pg : c.Ms,
            unknownTypes || c.Nullable)).ToArray();
        var select = "SELECT " + string.Join(", ", _orderColumns.Select(c => "o." + c.Column));
        SqlTemplate? with = withCte ? new SqlTemplate(["recent AS (SELECT * FROM " + Table("orders") + " WHERE tenant_id = ", ")"], [0]) : null;
        var sql = withCte
            ? new SqlTemplate([select + " FROM recent o"], [])
            : new SqlTemplate([select + " FROM " + Table("orders") + " o WHERE o.tenant_id = ", ""], [0]);
        var description = new SqlSourceDescription("Test.Data.Orders", sql, columns, 1, with);
        return new SqlSource<TOrder>(Session, Dialect, description, [Tenant()]);
    }

    public SqlSource<TLine> Lines(bool withCte = false)
    {
        SqlColumn[] columns =
        [
            new("Id", "id", IsPostgres ? "integer" : "int", false),
            new("OrderId", "order_id", IsPostgres ? "integer" : "int", false),
            new("Qty", "qty", IsPostgres ? "integer" : "int", false),
            new("ProductId", "product_id", "bigint", false),
        ];
        SqlTemplate? with = withCte ? new SqlTemplate(["lines_cte AS (SELECT * FROM " + Table("lines") + ")"], []) : null;
        var sql = new SqlTemplate([withCte ? "SELECT l.id, l.order_id, l.qty, l.product_id FROM lines_cte l WHERE l.tenant_id = " : "SELECT l.id, l.order_id, l.qty, l.product_id FROM " + Table("lines") + " l WHERE l.tenant_id = ", ""], [0]);
        return new SqlSource<TLine>(Session, Dialect, new SqlSourceDescription("Test.Data.Lines", sql, columns, 1, with), [Tenant()]);
    }

    public SqlSource<TProduct> Products() =>
        new(Session, Dialect, new SqlSourceDescription("Test.Data.Products",
            new SqlTemplate(["SELECT p.id, p.name FROM " + Table("products") + " p"], []),
            [new("Id", "id", "bigint", false), new("Name", "name", IsPostgres ? "character varying" : "nvarchar(100)", false)], 0), []);

    public SqlSource<TCustomer> Customers() =>
        new(Session, Dialect, new SqlSourceDescription("Test.Data.Customers",
            new SqlTemplate(["SELECT c.id, c.name FROM " + Table("customers") + " c WHERE c.tenant_id = ", ""], [0]),
            [new("Id", "id", IsPostgres ? "integer" : "int", false), new("Name", "name", IsPostgres ? "character varying" : "nvarchar(100)", false)], 1), [Tenant()]);

    /// <summary>Orders with every navigation's source declared (lines, customer, and the lines' product).</summary>
    public ODataSqlQuery<TOrder> All(ODataQuery<TOrder> q, SqlSource<TOrder>? orders = null) =>
        q.ApplyTo(orders ?? Orders())
            .Expand(o => o.Lines, Lines(), o => o.Id, l => l.OrderId)
            .Expand(o => o.Customer, Customers(), o => o.CustomerId, c => c.Id)
            .Expand((TLine l) => l.Product, Products(), l => l.ProductId, p => p.Id);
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

    public string Name => inner.Name;

    public bool PagingNeedsOrderBy => inner.PagingNeedsOrderBy;

    public string LikeEscapeClause => inner.LikeEscapeClause;

    public void AppendIdentifier(System.Text.StringBuilder sb, string identifier) => inner.AppendIdentifier(sb, identifier);

    public ParameterScope CreateBatchScope() => inner.CreateBatchScope();

    public ParameterScope CreateStatementScope(ParameterScope batchScope) => inner.CreateStatementScope(batchScope);

    public void AppendPaging(SqlWriter writer, SqlParam take, SqlParam? skip) => inner.AppendPaging(writer, take, skip);

    public string EscapeLike(string literal) => inner.EscapeLike(literal);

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
        var reader = new DataTableReader(results(statements));
        return Task.FromResult(new ComposedReader(reader, new NoOwner()));
    }

    public bool IsDataError(DbException exception) => exception is FakeDataError;

    public bool IsTimeout(DbException exception) => exception is FakeTimeout;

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

    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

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

/// <summary>Composition entry points for tests.</summary>
internal static class Composer
{
    public static ODataQuery<T> Query<T>(string query, Language.ODataRequestKind kind = Language.ODataRequestKind.Collection, string? key = null, ODataLimits? limits = null)
        where T : IODataEntity<T>
    {
        limits ??= ODataLimits.Default;
        var raw = new List<KeyValuePair<string, string>>();
        foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=', StringComparison.Ordinal);
            raw.Add(new(eq < 0 ? part : part[..eq], eq < 0 ? "" : part[(eq + 1)..]));
        }

        return ODataQuery<T>.Create(raw, kind, key, limits, new ODataRequestInfo
        {
            ServiceRoot = "http://host/odata",
            EntitySet = "Orders",
            RequestUrl = "http://host/odata/Orders",
            RawQuery = raw,
            PageSize = limits.PageSize,
        });
    }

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
