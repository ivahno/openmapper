using System.Collections;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using OpenAutoMapper.OData.Testing;
using OpenAutoMapper.Sql;
using OpenAutoMapper.Sql.Composition;
using OpenAutoMapper.Sql.Postgres;

namespace OpenAutoMapper.OData.AotProbe;

/// <summary>An event with a DateTime member: written in the service's time zone.</summary>
[ODataEntity]
public sealed partial class EventDto
{
    public int Id { get; init; }

    public DateTime At { get; init; }
}

/// <summary>A query without HTTP, natively: parse, read rows by their members' types, count, write JSON.</summary>
internal static class QueryProbe
{
    private static readonly SqlSourceDescription _orders = new(
        "Probe.Orders",
        new SqlTemplate(["SELECT o.id, o.number, o.total, o.status, o.note FROM orders o"], []),
        [
            new("Id", "id", "integer", false),
            new("Number", "number", "character varying", false),
            new("Total", "total", "numeric", false),
            new("Status", "status", "integer", false),
            new("Note", "note", "character varying", true),
        ]);

    public static async Task RunAsync()
    {
        // The page selects in member order (Id, Status, Note); rows come back in $select order.
        var rows = new[] { new FakeDataReader(1, 1, null), new FakeDataReader(2, 2, "two") };
        var source = new SqlSource<OrderDto>(new ProbeSession(), new ProbeDialect(rows), _orders, []);
        var query = ODataQuery.Parse<OrderDto>("$filter=Total gt 5 and Status ne 'New'&$select=Note,Id,Status&$orderby=Id desc");
        Console.WriteLine("columns " + string.Join(",", query.Columns));
        await foreach (var row in query.ReadRowsAsync(source, new ODataReadOptions { Paging = ODataPaging.None }))
        {
            var values = new StringBuilder();
            for (var i = 0; i < row.FieldCount; i++)
            {
                values.Append(i > 0 ? " " : "").Append(row.GetName(i)).Append('=').Append(row.GetValue(i) is { } value ? Convert.ToString(value, CultureInfo.InvariantCulture) : "null")
                    .Append(':').Append(row.GetFieldType(i).Name);
            }

            Console.WriteLine("row " + values + " status " + row.GetString(2));
        }

        Console.WriteLine("count " + (await query.CountAsync(source)).ToString(CultureInfo.InvariantCulture));
        using var json = new MemoryStream();
        await query.WriteJsonAsync(json, source);
        Console.WriteLine("json " + Encoding.UTF8.GetString(json.ToArray()));

        // A DateTime member under a service time zone (custom, so the output doesn't depend on the host's zones):
        // the literal takes the zone, the row keeps the stored value, the JSON shows the zone's offset.
        var zone = TimeZoneInfo.CreateCustomTimeZone("Probe/Minus8", TimeSpan.FromHours(-8), "Probe", "Probe");
        var events = new SqlSource<EventDto>(new ProbeSession(), new ProbeDialect([new FakeDataReader(1, new DateTime(2026, 12, 11, 8, 0, 0))]), _events, []);
        var zoned = ODataQuery.Parse<EventDto>("$filter=At ge 2026-12-11T00:00:00Z", new ODataServiceOptions { DateTimeZone = zone });
        await foreach (var row in zoned.ReadRowsAsync(events))
        {
            Console.WriteLine("event " + row.GetInt32(0).ToString(CultureInfo.InvariantCulture) + " " + row.GetDateTime(1).ToString("O", CultureInfo.InvariantCulture));
        }

        json.SetLength(0);
        await zoned.WriteJsonAsync(json, events);
        Console.WriteLine("json " + Encoding.UTF8.GetString(json.ToArray()));
    }

    private static readonly SqlSourceDescription _events = new(
        "Probe.Events",
        new SqlTemplate(["SELECT e.id, e.at FROM events e"], []),
        [new("Id", "id", "integer", false), new("At", "at", "timestamp without time zone", false)]);

    /// <summary>The PostgreSQL dialect, with each round trip answered by the canned rows (a count by their number).</summary>
    private sealed class ProbeDialect(FakeDataReader[] rows) : ISqlDialect
    {
        private static PostgresDialect Inner => PostgresDialect.Instance;

        public bool PagingNeedsOrderBy => Inner.PagingNeedsOrderBy;

        public void AppendIdentifier(StringBuilder sb, string identifier) => Inner.AppendIdentifier(sb, identifier);

        public ParameterScope CreateBatchScope() => Inner.CreateBatchScope();

        public ParameterScope CreateStatementScope(ParameterScope batchScope) => Inner.CreateStatementScope(batchScope);

        public void AppendPaging(SqlWriter writer, SqlParam take, SqlParam? skip) => Inner.AppendPaging(writer, take, skip);

        public void AppendFunction(SqlWriter writer, ScalarFunction scalarFunction, ValueKind argumentKind, ReadOnlySpan<Action<SqlWriter>> arguments) =>
            Inner.AppendFunction(writer, scalarFunction, argumentKind, arguments);

        public void AppendAggregate(SqlWriter writer, AggregateKind aggregate, ValueKind source, Action<SqlWriter>? argument) =>
            Inner.AppendAggregate(writer, aggregate, source, argument);

        public void AppendNullOrdering(StringBuilder sb, bool descending, bool nullable) => Inner.AppendNullOrdering(sb, descending, nullable);

        public string Constant(bool value) => Inner.Constant(value);

        public Task<ComposedReader> ExecuteReaderAsync(ISqlSession session, IReadOnlyList<ComposedStatement> statements, ParameterScope batchScope, CancellationToken cancellationToken)
        {
            DbDataReader reader = statements[0].Sql.StartsWith("SELECT COUNT(", StringComparison.Ordinal)
                ? new RowsReader([new FakeDataReader((long)rows.Length)])
                : new RowsReader(rows);
            return Task.FromResult(new ComposedReader(reader, reader));
        }

        public bool IsDataError(DbException exception) => false;

        public bool IsTimeout(DbException exception) => false;

        public bool IsOpenTimeout(Exception exception, DbConnection connection, TimeSpan waited) => false;
    }

    private sealed class ProbeSession : ISqlSession
    {
        public DbConnection Connection { get; } = new OpenConnection();

        public DbTransaction? Transaction => null;

        public int? CommandTimeout => null;

        public DbCommand CreateCommand(string sql) => throw new NotSupportedException();
    }

    private sealed class OpenConnection : DbConnection
    {
        [AllowNull]
        public override string ConnectionString { get; set; } = "";

        public override string Database => "probe";

        public override string DataSource => "probe";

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

    /// <summary>Rows, each a FakeDataReader, read one after another.</summary>
    private sealed class RowsReader(FakeDataReader[] rows) : DbDataReader
    {
        private int _current = -1;

        private FakeDataReader Row => rows[_current];

        public override int FieldCount => Row.FieldCount;

        public override object this[int ordinal] => Row[ordinal];

        public override object this[string name] => throw new NotSupportedException();

        public override int Depth => 0;

        public override bool HasRows => rows.Length > 0;

        public override bool IsClosed => false;

        public override int RecordsAffected => -1;

        public override bool Read() => ++_current < rows.Length;

        public override bool NextResult() => false;

        public override bool IsDBNull(int ordinal) => Row.IsDBNull(ordinal);

        public override object GetValue(int ordinal) => Row.GetValue(ordinal);

        public override bool GetBoolean(int ordinal) => Row.GetBoolean(ordinal);

        public override byte GetByte(int ordinal) => Row.GetByte(ordinal);

        public override short GetInt16(int ordinal) => Row.GetInt16(ordinal);

        public override int GetInt32(int ordinal) => Row.GetInt32(ordinal);

        public override long GetInt64(int ordinal) => Row.GetInt64(ordinal);

        public override float GetFloat(int ordinal) => Row.GetFloat(ordinal);

        public override double GetDouble(int ordinal) => Row.GetDouble(ordinal);

        public override decimal GetDecimal(int ordinal) => Row.GetDecimal(ordinal);

        public override string GetString(int ordinal) => Row.GetString(ordinal);

        public override Guid GetGuid(int ordinal) => Row.GetGuid(ordinal);

        public override DateTime GetDateTime(int ordinal) => Row.GetDateTime(ordinal);

        public override char GetChar(int ordinal) => Row.GetChar(ordinal);

        public override T GetFieldValue<T>(int ordinal) => Row.GetFieldValue<T>(ordinal);

        [return: DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicProperties)]
        public override Type GetFieldType(int ordinal) => Row.GetFieldType(ordinal);

        public override string GetDataTypeName(int ordinal) => Row.GetDataTypeName(ordinal);

        public override string GetName(int ordinal) => Row.GetName(ordinal);

        public override int GetOrdinal(string name) => Row.GetOrdinal(name);

        public override int GetValues(object[] values) => throw new NotSupportedException();

        public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();

        public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();

        public override IEnumerator GetEnumerator() => throw new NotSupportedException();
    }
}
