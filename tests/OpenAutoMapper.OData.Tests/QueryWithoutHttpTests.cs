using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using OpenAutoMapper.Sql.Composition;
using OpenAutoMapper.Sql.Postgres;
using OpenAutoMapper.Sql.SqlServer;
using Xunit;

namespace OpenAutoMapper.OData.Tests;

/// <summary>
/// <see cref="ODataQuery"/> (1.4.0 M3), without a database: parsing and its errors, column order, paging, the row cap,
/// the values a row returns, and that the JSON it writes is the service's. The parity suite runs it on both databases
/// against the service (same rows, order and counts) and reads 200,000 rows with bounded memory.
/// </summary>
public sealed class QueryWithoutHttpTests
{
    private static readonly TimeZoneInfo _la = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");

    /// <summary>Canned rows, paged as the statement's LIMIT/OFFSET or OFFSET/FETCH says (as a database would).</summary>
    private static (CannedDialect Dialect, Sources Sources) Canned(ISqlDialect inner)
    {
        var dialect = new CannedDialect(inner, statements => statements.Select(s => Paged(s, CannedRows.Answer([s])[0])).ToArray());
        return (dialect, new Sources(new FakeSession(), dialect));
    }

    /// <summary>A parameter's value as the provider sends it ($n: the n-th of the statement; @name: by name).</summary>
    private static object? Parameter(ComposedStatement statement, string placeholder) => placeholder.StartsWith('$')
        ? statement.Scope.Parameters[int.Parse(placeholder[1..], System.Globalization.CultureInfo.InvariantCulture) - 1].Value
        : statement.Scope.Parameters.Single(p => p.ParameterName == placeholder).Value;

    private static System.Data.DataTable Paged(ComposedStatement statement, System.Data.DataTable table)
    {
        var m = System.Text.RegularExpressions.Regex.Match(statement.Sql, @"(?:LIMIT (\$\d+)(?: OFFSET (\$\d+))?|OFFSET (@p\d+|0) ROWS FETCH NEXT (@p\d+) ROWS ONLY)$");
        if (!m.Success)
        {
            return table;
        }

        long Value(string placeholder) => placeholder == "0" ? 0 : Convert.ToInt64(Parameter(statement, placeholder), System.Globalization.CultureInfo.InvariantCulture);
        var take = Value(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[4].Value);
        var skip = m.Groups[2].Success ? Value(m.Groups[2].Value) : m.Groups[3].Success ? Value(m.Groups[3].Value) : 0;
        var paged = table.Clone();
        foreach (var row in table.Rows.Cast<System.Data.DataRow>().Skip((int)skip).Take((int)Math.Min(take, int.MaxValue)))
        {
            paged.ImportRow(row);
        }

        return paged;
    }

    private static async Task<List<object?[]>> RowsAsync(ODataQuery<TOrder> query, Sources sources, ODataReadOptions? options = null)
    {
        var rows = new List<object?[]>();
        await foreach (var row in query.ReadRowsAsync(sources.Orders(), options))
        {
            var values = new object?[row.FieldCount];
            for (var i = 0; i < values.Length; i++)
            {
                values[i] = row.GetValue(i);
            }

            rows.Add(values);
        }

        return rows;
    }

    [Fact]
    public void Parsing_validates_as_the_service_does()
    {
        Assert.Throws<ODataException>(() => ODataQuery.Parse<TOrder>("$filter=Nope eq 1")).Code.Should().Be("UnknownProperty");
        Assert.Throws<ODataException>(() => ODataQuery.Parse<TOrder>("$top=101")).Code.Should().Be("LimitExceeded");
        Assert.Throws<ODataException>(() => ODataQuery.Parse<TOrder>("$filter=Id eq 1&$filter=Id eq 2")).Code.Should().Be("DuplicateQueryOption");
        Assert.Throws<ODataException>(() => ODataQuery.Parse<TOrder>("$filter=" + new string('x', 5000))).Code.Should().Be("LimitExceeded");
        var expand = Assert.Throws<ODataException>(() => ODataQuery.Parse<TOrder>("$expand=Lines"));
        (expand.Code, expand.Target).Should().Be(("NotSupported", "$expand"));
        Assert.Throws<ODataException>(() => ODataQuery.Parse<TOrder>("$apply=aggregate(Total with sum as S)")).Target.Should().Be("$apply");
        var query = new QueryCollection(new Dictionary<string, StringValues> { ["$filter"] = new(["Id eq 1", "Id eq 2"]) });
        Assert.Throws<ODataException>(() => ODataQuery.Parse<TOrder>(query)).Code.Should().Be("DuplicateQueryOption");
        Assert.Throws<ArgumentOutOfRangeException>(() => ODataQuery.Parse<TOrder>("", new ODataServiceOptions { Limits = new ODataLimits { PageSize = 0 } }));
    }

    [Theory]
    [InlineData("", "Id,Name,Total,Status,Flags,Note,Created,Day,At,Ratio,Score,Uid,Active,Stamp,Small,Big,CustomerId")]
    [InlineData("$select=Stamp,Id,Name,Stamp", "Stamp,Id,Name")]
    [InlineData("$select=Name,*", "Id,Name,Total,Status,Flags,Note,Created,Day,At,Ratio,Score,Uid,Active,Stamp,Small,Big,CustomerId")]
    [InlineData("?%24select=Note%2CId", "Note,Id")]
    public void Columns_follow_select(string text, string columns) =>
        string.Join(",", ODataQuery.Parse<TOrder>(text).Columns).Should().Be(columns);

    [Fact]
    public async Task A_row_holds_the_selected_values_as_stored_in_select_order()
    {
        var (dialect, sources) = Canned(PostgresDialect.Instance);
        var query = ODataQuery.Parse<TOrder>("$select=Stamp,Id,Status,Flags,Note,Day,Created&$orderby=Stamp desc", new ODataServiceOptions { DateTimeZone = _la });
        var rows = await RowsAsync(query, sources);
        rows.Should().HaveCount(3);
        rows[0].Should().Equal(new DateTime(2026, 12, 11, 23, 30, 0), 1, 1L, 3L, null, new DateOnly(2026, 12, 11), new DateTimeOffset(2026, 12, 11, 8, 0, 0, TimeSpan.FromHours(-8)));
        rows[2][0].Should().BeNull();
        dialect.Executed.Single().Single().Sql.Should().Contain("ORDER BY q.\"stamp\" DESC NULLS LAST, q.\"id\"");

        await foreach (var row in query.ReadRowsAsync(sources.Orders()))
        {
            row.GetName(0).Should().Be("Stamp");
            row.GetOrdinal("Stamp").Should().Be(0);
            row.GetOrdinal("stamp").Should().Be(0);
            row.GetOrdinal("Id").Should().Be(1);
            Assert.Throws<ArgumentException>(() => row.GetOrdinal("Name"));
            row.GetFieldType(0).Should().Be(typeof(DateTime));
            row.GetFieldType(2).Should().Be(typeof(long));
            row.GetDateTime(0).Should().Be(new DateTime(2026, 12, 11, 23, 30, 0), "values are as stored, not moved to the service's zone");
            row.GetInt32(1).Should().Be(1);
            (row.GetString(2), row.GetInt64(2), row.GetString(3)).Should().Be(("Paid", 1L, "Gift,Express"));
            row.IsNull(4).Should().BeTrue();
            row.GetString(4).Should().BeNull();
            Assert.Throws<InvalidCastException>(() => row.GetInt64(1)).Message.Should().Contain("Column 1 ('Id') is Edm.Int32; GetInt64 doesn't read it");
            Assert.Throws<InvalidCastException>(() => row.GetString(1));
            row.GetDateOnly(5).Should().Be(new DateOnly(2026, 12, 11));
            row.GetDateTimeOffset(6).Offset.Should().Be(TimeSpan.FromHours(-8));
            break;
        }

        var last = 0;
        await foreach (var row in query.ReadRowsAsync(sources.Orders()))
        {
            if (++last == 3)
            {
                Assert.Throws<InvalidOperationException>(() => row.GetDateTime(0)).Message.Should().Contain("Column 0 ('Stamp') is null in this row");
            }
        }
    }

    [Theory]
    [InlineData(ODataPaging.None, "$filter=Id gt 0&$top=1&$skip=1&$count=true", 3, "LIMIT $3", int.MaxValue)]
    [InlineData(ODataPaging.Query, "$filter=Id gt 0&$top=2&$skip=1", 2, "LIMIT $3 OFFSET $4", 2)]
    [InlineData(ODataPaging.Query, "$filter=Id gt 0", 3, "LIMIT $3", int.MaxValue)]
    [InlineData(ODataPaging.Server, "$filter=Id gt 0", 2, "LIMIT $3", 2)]
    [InlineData(ODataPaging.Server, "$filter=Id gt 0&$top=1", 1, "LIMIT $3", 1)]
    public async Task Paging_takes_top_and_skip_as_asked(ODataPaging paging, string text, int rows, string tail, long limit)
    {
        var (dialect, sources) = Canned(PostgresDialect.Instance);
        var query = ODataQuery.Parse<TOrder>(text, new ODataServiceOptions { Limits = new ODataLimits { PageSize = 2 } });
        (await RowsAsync(query, sources, new ODataReadOptions { Paging = paging })).Should().HaveCount(rows);
        var statement = dialect.Executed.Single().Single();
        statement.Sql.Should().EndWith(tail);
        Convert.ToInt64(Parameter(statement, "$3"), System.Globalization.CultureInfo.InvariantCulture).Should().Be(limit);
        statement.Sql.Should().NotContain("COUNT", "a read has no count statement");
    }

    [Fact]
    public async Task MaxRows_stops_the_read_with_a_413_after_the_rows_it_allows()
    {
        var (dialect, sources) = Canned(SqlServerDialect.Instance);
        var query = ODataQuery.Parse<TOrder>("$select=Id");
        var seen = new List<int>();
        var ex = await Assert.ThrowsAsync<ODataException>(async () =>
        {
            await foreach (var row in query.ReadRowsAsync(sources.Orders(), new ODataReadOptions { Paging = ODataPaging.None, MaxRows = 2 }))
            {
                seen.Add(row.GetInt32(0));
            }
        });
        (ex.Status, ex.Code).Should().Be((413, "LimitExceeded"));
        seen.Should().Equal(1, 2);
        Parameter(dialect.Executed.Single().Single(), "@p1").Should().Be(3, "one row past the cap is read to know it was passed");

        (await RowsAsync(query, sources, new ODataReadOptions { MaxRows = 3 })).Should().HaveCount(3, "exactly the cap is fine");
        (await RowsAsync(ODataQuery.Parse<TOrder>("$top=2"), sources, new ODataReadOptions { MaxRows = 2 })).Should().HaveCount(2, "$top within the cap reads no extra row");
        foreach (var bad in new long?[] { 0, -1, int.MaxValue })
        {
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await RowsAsync(query, sources, new ODataReadOptions { MaxRows = bad }));
        }

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await RowsAsync(query, sources, new ODataReadOptions { Paging = (ODataPaging)7 }));
    }

    [Fact]
    public async Task Count_runs_only_the_count_statement_of_the_filter()
    {
        var (dialect, sources) = Canned(SqlServerDialect.Instance);
        var query = ODataQuery.Parse<TOrder>("$filter=Stamp ge 2026-12-11T00:00:00-08:00&$top=1&$skip=2&$orderby=Name", new ODataServiceOptions { DateTimeZone = _la });
        (await query.CountAsync(sources.Orders())).Should().Be(3);
        var statement = dialect.Executed.Single().Single();
        statement.Sql.Should().StartWith("SELECT COUNT_BIG(*) FROM (").And.NotContain("OFFSET").And.NotContain("ORDER BY");
        Parameter(statement, "@p1").Should().Be(new DateTime(2026, 12, 11, 0, 0, 0), "the literal takes the zone");
        statement.Scope.Parameters.Should().HaveCount(2, "the tenant and the literal");
    }

    [Fact]
    public async Task Any_and_all_need_the_service_and_top_zero_reads_nothing()
    {
        var (dialect, sources) = Canned(PostgresDialect.Instance);
        var ex = Assert.Throws<ODataException>(() => ODataQuery.Parse<TOrder>("$filter=Id gt 0 and Lines/any(l: l/Qty gt 1)"));
        (ex.Status, ex.Code, ex.Target).Should().Be((400, "NotSupported", "$filter"));
        (await RowsAsync(ODataQuery.Parse<TOrder>("$top=0"), sources)).Should().BeEmpty();
        dialect.Executed.Should().BeEmpty();
    }

    [Theory]
    [InlineData("https://api.example.com/odata/Orders?$filter=Id%20eq%202&$select=Id")]
    [InlineData("/odata/Orders?$filter=Id%20eq%202&$select=Id")]
    [InlineData("?$filter=Id%20eq%202&$select=Id")]
    [InlineData("$filter=Id%20eq%202&$select=Id")]
    [InlineData("$filter=Id eq 2&$select=Id")]
    [InlineData("https://h/odata/Customers(Id=5)/Orders?$filter=Id%20eq%202&$select=Id")]
    [InlineData("/odata;v=2/Orders?$filter=Id%20eq%202&$select=Id")]
    [InlineData("/odata/R&D/Orders?$filter=Id%20eq%202&$select=Id#top")]
    [InlineData("HTTPS://h/odata/Orders?$filter=Id%20eq%202")]
    public void A_URL_a_path_or_a_query_string_parse_alike(string text) =>
        ODataQuery.Parse<TOrder>(text).Plan.Filter.Should().NotBeNull(text);

    [Theory]
    [InlineData("odata/Orders?$filter=Id%20eq%202")]
    [InlineData("??$filter=Id%20eq%202")]
    public void A_path_without_its_leading_slash_is_refused_rather_than_its_filter_dropped(string text) =>
        Assert.Throws<ODataException>(() => ODataQuery.Parse<TOrder>(text)).Code.Should().Be("InvalidQueryOption");

    [Fact]
    public void A_question_mark_in_a_literal_stays_in_the_filter_and_a_plus_is_a_space()
    {
        var query = ODataQuery.Parse<TOrder>("$filter=Name eq 'a?b' and Note eq 'c%2Bd'&$select=Id");
        var (sql, ps) = Composer.Sql(Sources.SqlServer.All(new ParsedQuery<TOrder>(query.Plan, new ODataRequestInfo
        {
            ServiceRoot = "",
            EntitySet = "Orders",
            RequestUrl = "",
            RawQuery = [],
            PageSize = 100,
        })));
        BaselineTests.Describe(ps).Should().Contain("'a?b'").And.Contain("'c+d'");
        sql.Should().Contain("q.[name] = @p1");
        // As in a URL, an unencoded '+' is a space: 'C++' is the literal 'C  ' (the docs say to send %2B).
        var plus = ODataQuery.Parse<TOrder>("$filter=Name eq 'C++'&$select=Id");
        BaselineTests.Describe(Composer.Sql(Sources.SqlServer.All(new ParsedQuery<TOrder>(plus.Plan, new ODataRequestInfo
        {
            ServiceRoot = "",
            EntitySet = "Orders",
            RequestUrl = "",
            RawQuery = [],
            PageSize = 100,
        }))).Parameters).Should().Contain("'C  '");
    }

    [Fact]
    public void MaxQueryLength_counts_the_query_as_sent_encoded()
    {
        var limits = new ODataServiceOptions { Limits = new ODataLimits { MaxQueryLength = 40 } };
        var padded = "$filter=Id" + string.Concat(Enumerable.Repeat("%20", 10)) + "eq%201";
        Assert.Throws<ODataException>(() => ODataQuery.Parse<TOrder>(padded, limits)).Code.Should().Be("LimitExceeded", "48 characters as sent");
        ODataQuery.Parse<TOrder>("$filter=Id%20eq%201", limits).Should().NotBeNull();
        var collection = new QueryCollection(new Dictionary<string, StringValues> { ["$filter"] = "Id" + new string(' ', 10) + "eq 1" });
        Assert.Throws<ODataException>(() => ODataQuery.Parse<TOrder>(collection, limits)).Code.Should().Be("LimitExceeded");

        // With its '?', as the service counts Request.QueryString: "?$top=10" is 8.
        ODataQuery.Parse<TOrder>("$top=10", new ODataServiceOptions { Limits = new ODataLimits { MaxQueryLength = 8 } }).Should().NotBeNull();
        Assert.Throws<ODataException>(() => ODataQuery.Parse<TOrder>("$top=10", new ODataServiceOptions { Limits = new ODataLimits { MaxQueryLength = 7 } }));
        Assert.Throws<ODataException>(() => ODataQuery.Parse<TOrder>("?$top=10", new ODataServiceOptions { Limits = new ODataLimits { MaxQueryLength = 7 } }));
        Assert.Throws<ODataException>(() => ODataQuery.Parse<TOrder>(new QueryCollection(new Dictionary<string, StringValues> { ["$top"] = "10" }), new ODataServiceOptions { Limits = new ODataLimits { MaxQueryLength = 7 } }));

        // Characters a client sends raw ($ ( ) , : ' and the like) count one each: "?$filter=(Id%20eq%201)" is 22.
        var raw = new QueryCollection(new Dictionary<string, StringValues> { ["$filter"] = "(Id eq 1)" });
        ODataQuery.Parse<TOrder>(raw, new ODataServiceOptions { Limits = new ODataLimits { MaxQueryLength = 22 } }).Should().NotBeNull();
        Assert.Throws<ODataException>(() => ODataQuery.Parse<TOrder>(raw, new ODataServiceOptions { Limits = new ODataLimits { MaxQueryLength = 21 } }));

        // QueryString overload keeps exact percent-encoded length, and MaxQueryLength is rejected before parsing query options.
        ODataQuery.Parse<TOrder>(new QueryString("?$top=10"), new ODataServiceOptions { Limits = new ODataLimits { MaxQueryLength = 8 } }).Plan.Top.Should().Be(10);
        ODataQuery.Parse<TOrder>(QueryString.Empty).Plan.Top.Should().BeNull();
        Assert.Throws<ODataException>(() => ODataQuery.Parse<TOrder>(new QueryString("?$top=10"), new ODataServiceOptions { Limits = new ODataLimits { MaxQueryLength = 7 } })).Code.Should().Be("LimitExceeded");
        Assert.Throws<ODataException>(() => ODataQuery.Parse<TOrder>("$filter=Id eq 1&$filter=Id eq 2", new ODataServiceOptions { Limits = new ODataLimits { MaxQueryLength = 10 } })).Code.Should().Be("LimitExceeded");

        // Reusing one ODataServiceOptions instance resolves limits and DateTimeZone once and stays consistent.
        var shared = new ODataServiceOptions { DateTimeZone = _la, Limits = new ODataLimits { MaxQueryLength = 128 } };
        ODataQuery.Parse<TOrder>("$filter=Stamp ge 2026-12-11T00:00:00-08:00", shared).Plan.DateTimeZone.Should().NotBeNull();
        ODataQuery.Parse<TOrder>("$select=Id", shared).Plan.DateTimeZone.Should().NotBeNull();
    }

    [Fact]
    public void A_question_mark_after_a_fragment_starts_no_query()
    {
        ODataQuery.Parse<TOrder>("/odata/Orders#frag?$top=1").Plan.Top.Should().BeNull();
        ODataQuery.Parse<TOrder>("?$top=10#frag").Plan.Top.Should().Be(10, "a bare query string loses its fragment too");
    }

    [Theory]
    [InlineData(true, 503)]
    [InlineData(false, 400)]
    public async Task An_error_in_the_rows_drained_after_a_break_is_mapped_as_a_reads(bool timeout, int status)
    {
        // The fake connection is open, so a break drains the rest; the second row fails.
        var (dialect, sources) = Canned(PostgresDialect.Instance);
        dialect.Wrap = reader => new FailingReader(reader, rows: 1, timeout ? new FakeTimeout() : new FakeDataError());
        var error = await Assert.ThrowsAsync<ODataException>(async () =>
        {
            await foreach (var row in ODataQuery.Parse<TOrder>("$orderby=Id").ReadRowsAsync(sources.Orders(), new ODataReadOptions { Paging = ODataPaging.None }))
            {
                break;
            }
        });
        error.Status.Should().Be(status);
    }

    /// <summary>A reader that throws <paramref name="error"/> on the read after <paramref name="rows"/> rows.</summary>
    private sealed class FailingReader(System.Data.Common.DbDataReader inner, int rows, Exception error) : System.Data.Common.DbDataReader
    {
        private int _read;

        public override object this[int ordinal] => inner[ordinal];

        public override object this[string name] => inner[name];

        public override int Depth => inner.Depth;

        public override int FieldCount => inner.FieldCount;

        public override bool HasRows => inner.HasRows;

        public override bool IsClosed => inner.IsClosed;

        public override int RecordsAffected => inner.RecordsAffected;

        public override bool Read() => ++_read > rows ? throw error : inner.Read();

        public override bool NextResult() => inner.NextResult();

        public override bool GetBoolean(int ordinal) => inner.GetBoolean(ordinal);

        public override byte GetByte(int ordinal) => inner.GetByte(ordinal);

        public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => inner.GetBytes(ordinal, dataOffset, buffer, bufferOffset, length);

        public override char GetChar(int ordinal) => inner.GetChar(ordinal);

        public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => inner.GetChars(ordinal, dataOffset, buffer, bufferOffset, length);

        public override string GetDataTypeName(int ordinal) => inner.GetDataTypeName(ordinal);

        public override DateTime GetDateTime(int ordinal) => inner.GetDateTime(ordinal);

        public override decimal GetDecimal(int ordinal) => inner.GetDecimal(ordinal);

        public override double GetDouble(int ordinal) => inner.GetDouble(ordinal);

        public override System.Collections.IEnumerator GetEnumerator() => inner.GetEnumerator();

        public override Type GetFieldType(int ordinal) => inner.GetFieldType(ordinal);

        public override float GetFloat(int ordinal) => inner.GetFloat(ordinal);

        public override Guid GetGuid(int ordinal) => inner.GetGuid(ordinal);

        public override short GetInt16(int ordinal) => inner.GetInt16(ordinal);

        public override int GetInt32(int ordinal) => inner.GetInt32(ordinal);

        public override long GetInt64(int ordinal) => inner.GetInt64(ordinal);

        public override string GetName(int ordinal) => inner.GetName(ordinal);

        public override int GetOrdinal(string name) => inner.GetOrdinal(name);

        public override string GetString(int ordinal) => inner.GetString(ordinal);

        public override object GetValue(int ordinal) => inner.GetValue(ordinal);

        public override int GetValues(object[] values) => inner.GetValues(values);

        public override bool IsDBNull(int ordinal) => inner.IsDBNull(ordinal);
    }

    [Fact]
    public void Read_arguments_are_checked_when_called_not_when_enumerated()
    {
        var query = ODataQuery.Parse<TOrder>("");
        Assert.Throws<ArgumentNullException>(() => query.ReadRowsAsync(null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => query.ReadRowsAsync(Sources.Postgres.Orders(), new ODataReadOptions { MaxRows = 0 }));
    }

    [Theory]
    [InlineData("$top=0&$count=true", false)]
    [InlineData("$top=0", false)]
    [InlineData("$select=Id,Stamp,Status&$filter=Stamp ne null&$orderby=Stamp desc&$count=true&$top=5", true)]
    [InlineData("$select=Stamp,Name", false)]
    [InlineData("", true)]
    public async Task The_JSON_is_the_services_collection_body(string text, bool zoned)
    {
        // The service's body over the same canned rows, without @odata.context and @odata.nextLink.
        var options = zoned ? new ODataServiceOptions { DateTimeZone = _la } : new ODataServiceOptions();
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddScoped<FakeSession>();
        await using var app = builder.Build();
        var (_, sources) = Canned(PostgresDialect.Instance);
        app.MapODataService<FakeSession>("/odata", options)
            .MapEntitySet("Orders", s => new Sources(s, sources.Dialect).Orders())
            .MapEntitySet("Lines", s => new Sources(s, sources.Dialect).Lines())
            .MapEntitySet("Products", s => new Sources(s, sources.Dialect).Products())
            .MapEntitySet("Customers", s => new Sources(s, sources.Dialect).Customers());
        await app.StartAsync();
        using var client = app.GetTestClient();
        using var service = JsonDocument.Parse(await client.GetStringAsync(new Uri("/odata/Orders?" + text, UriKind.Relative)));

        using var stream = new MemoryStream();
        await ODataQuery.Parse<TOrder>(text, options).WriteJsonAsync(stream, sources.Orders());
        Encoding.UTF8.GetString(stream.ToArray()).Should().Be(Rebuild(service.RootElement));
        await app.StopAsync();

        // Without paging there is no count.
        stream.SetLength(0);
        await ODataQuery.Parse<TOrder>(text, options).WriteJsonAsync(stream, sources.Orders(), new ODataReadOptions { Paging = ODataPaging.None });
        Encoding.UTF8.GetString(stream.ToArray()).Should().NotContain("@odata.count");
    }

    /// <summary>The service's body as raw JSON text without its @odata.context member.</summary>
    private static string Rebuild(JsonElement body)
    {
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            foreach (var p in body.EnumerateObject().Where(p => p.Name is not "@odata.context"))
            {
                w.WritePropertyName(p.Name);
                w.WriteRawValue(p.Value.GetRawText(), skipInputValidation: true);
            }

            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }
}
