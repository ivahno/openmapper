using System.Data;
using System.Net;
using System.Text.Json;
using System.Xml.Linq;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenAutoMapper.Sql.Composition;
using OpenAutoMapper.Sql.Postgres;
using Xunit;

namespace OpenAutoMapper.OData.Tests;

/// <summary>
/// MapODataService / MapEntitySet over TestServer (ADR 0004 D5), with a dialect that answers each round trip with canned
/// result sets: binding, the JSON envelope, paging, key lookup, /$count, expansions, errors and cancellation.
/// </summary>
public sealed class HostingTests : IAsyncLifetime
{
    private WebApplication _app = null!;
    private HttpClient _client = null!;
    private Func<IReadOnlyList<ComposedStatement>, DataTable[]> _results = _ => [];
    private CannedDialect _dialect = null!;
    private ODataServiceBuilder _rooted = null!;
    private readonly List<(LogLevel Level, string Message, Exception? Exception)> _logs = [];

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(new ListLogger(_logs));
        builder.Services.AddScoped<FakeSession>();
        _app = builder.Build();
        _dialect = new CannedDialect(PostgresDialect.Instance, s => _results(s));
        var odata = _app.MapODataService("/odata/");
        odata.MapEntitySet<TOrder, FakeSession>("Orders", (q, s, _) =>
        {
            var src = new Sources(s, _dialect);
            return src.All(q, src.Orders());
        });
        odata.MapEntitySet<TOrder, FakeSession>("Bare", (q, s, _) => q.ApplyTo(new Sources(s, _dialect).Orders()));
        odata.MapEntitySet<TProduct, FakeSession>("Products", (q, s, _) => q.ApplyTo(new Sources(s, _dialect).Products()));
        odata.MapEntitySet<TCustomer, FakeSession>("Tenantless", (q, s, user) =>
            throw new ODataException(400, "MissingTenant", "No tenant."));
        _rooted = _app.MapODataService("/rooted");
        _rooted.ServiceRoot = new Uri("https://api.example.com/v1/odata/");
        _rooted.MapEntitySet<TOrder, FakeSession>("Orders", (q, s, _) => q.ApplyTo(new Sources(s, _dialect).Orders()));
        _rooted.MapEntitySet<TOrder, FakeSession>("Ctes", (q, s, _) =>
        {
            var src = new Sources(s, _dialect);
            return q.ApplyTo(src.Orders(withCte: true)).Expand(o => o.Lines, src.Lines(withCte: true), o => o.Id, l => l.OrderId);
        });
        await _app.StartAsync();
        _client = _app.GetTestClient();
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
    }

    private static DataTable Page(params (int Id, string Name)[] rows) =>
        Table.Of(["id", "name"], [typeof(int), typeof(string)], rows.Select(r => new object?[] { r.Id, r.Name }).ToArray());

    private async Task<(HttpStatusCode Status, string ContentType, JsonElement Json, HttpResponseMessage Response)> GetAsync(string url, string? prefer = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (prefer is not null)
        {
            request.Headers.Add("Prefer", prefer);
        }

        var response = await _client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        var type = response.Content.Headers.ContentType?.ToString() ?? "";
        using var document = JsonDocument.Parse(type.Contains("json", StringComparison.Ordinal) ? text : "\"" + text + "\"");
        return (response.StatusCode, type, document.RootElement.Clone(), response);
    }

    [Fact]
    public async Task The_service_document_lists_the_entity_sets()
    {
        var (status, type, json, response) = await GetAsync("/odata");
        status.Should().Be(HttpStatusCode.OK);
        type.Should().StartWith("application/json");
        response.Headers.GetValues("OData-Version").Should().Equal("4.0");
        json.GetProperty("@odata.context").GetString().Should().Be("/odata/$metadata");
        json.GetProperty("value").EnumerateArray().Select(v => v.GetProperty("name").GetString()).Should().Equal("Orders", "Bare", "Products", "Tenantless");
    }

    [Fact]
    public async Task Metadata_is_CSDL_with_each_type_once_and_the_container()
    {
        var response = await _client.GetAsync("/odata/$metadata");
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/xml");
        var xml = XDocument.Parse(await response.Content.ReadAsStringAsync());
        XNamespace edm = "http://docs.oasis-open.org/odata/ns/edm";
        var schema = xml.Descendants(edm + "Schema").Should().ContainSingle().Subject;
        schema.Attribute("Namespace")!.Value.Should().Be("Test");
        schema.Elements(edm + "EnumType").Select(e => e.Attribute("Name")!.Value).Should().Equal("TStatus", "TTags");
        schema.Elements(edm + "EntityType").Select(e => e.Attribute("Name")!.Value).Should().Equal("TOrder", "TLine", "TProduct", "TCustomer");
        var sets = schema.Element(edm + "EntityContainer")!.Elements(edm + "EntitySet").ToList();
        sets.Select(s => s.Attribute("Name")!.Value).Should().Equal("Orders", "Bare", "Products", "Tenantless");
        sets[0].Elements(edm + "NavigationPropertyBinding").Select(b => (b.Attribute("Path")!.Value, b.Attribute("Target")!.Value)).Should().Equal(("Customer", "Tenantless"));
    }

    [Fact]
    public async Task A_collection_writes_the_envelope_count_and_a_next_link_within_the_preferred_page_size()
    {
        _results = s => [Table.Count(5), Page((1, "a"), (2, "b"), (3, "c"))];
        var (status, type, json, response) = await GetAsync("/odata/Orders?$select=Id,Name&$count=true&foo=bar", "odata.maxpagesize=2");
        status.Should().Be(HttpStatusCode.OK);
        type.Should().Be("application/json; odata.metadata=minimal; odata.streaming=true");
        response.Headers.GetValues("Preference-Applied").Should().Equal("odata.maxpagesize=2");
        json.GetProperty("@odata.context").GetString().Should().Be("/odata/$metadata#Orders(Id,Name)");
        json.GetProperty("@odata.count").GetInt64().Should().Be(5);
        json.GetProperty("value").GetRawText().Should().Be("""[{"Id":1,"Name":"a"},{"Id":2,"Name":"b"}]""");
        json.GetProperty("@odata.nextLink").GetString().Should().Be("/odata/Orders?%24select=Id%2CName&%24count=true&foo=bar&%24skip=2");
        _dialect.Executed.Last()[^1].Sql.Should().EndWith("LIMIT $2");
    }

    [Fact]
    public async Task The_next_link_reduces_top_and_advances_skip()
    {
        _results = s => [Page((1, "a"), (2, "b"), (3, "c"))];
        var (_, _, json, _) = await GetAsync("/odata/Orders?$select=Id,Name&$top=5&$skip=4", "odata.maxpagesize=2");
        json.GetProperty("@odata.nextLink").GetString().Should().Be("/odata/Orders?%24select=Id%2CName&%24top=3&%24skip=6");

        _results = s => [Page((1, "a"), (2, "b"))];
        (_, _, json, _) = await GetAsync("/odata/Orders?$select=Id,Name&$top=2", "odata.maxpagesize=2");
        json.TryGetProperty("@odata.nextLink", out _).Should().BeFalse();
    }

    [Fact]
    public async Task A_forged_Host_header_reaches_no_URL_of_the_payload()
    {
        // 210f450 built @odata.context, @odata.nextLink and the service document from the request's Host header.
        _results = s => s.Count == 2 ? [Table.Count(5), Page((1, "a"), (2, "b"), (3, "c"))] : [Page((1, "a"))];
        foreach (var url in new[] { "http://attacker.example/odata/Orders?$select=Id,Name&$count=true", "http://attacker.example/odata", "http://attacker.example/odata/Orders(1)?$select=Id,Name" })
        {
            var (status, _, json, _) = await GetAsync(url, "odata.maxpagesize=2");
            status.Should().Be(HttpStatusCode.OK);
            json.GetRawText().Should().NotContain("attacker").And.Contain("\"@odata.context\":\"/odata/$metadata");
        }
    }

    [Fact]
    public async Task A_configured_service_root_makes_the_URLs_absolute()
    {
        _results = s => [Page((1, "a"), (2, "b"), (3, "c"))];
        var (_, _, json, _) = await GetAsync("http://attacker.example/rooted/Orders?$select=Id,Name", "odata.maxpagesize=2");
        json.GetProperty("@odata.context").GetString().Should().Be("https://api.example.com/v1/odata/$metadata#Orders(Id,Name)");
        json.GetProperty("@odata.nextLink").GetString().Should().Be("https://api.example.com/v1/odata/Orders?%24select=Id%2CName&%24skip=2");
        (_, _, json, _) = await GetAsync("http://attacker.example/rooted");
        json.GetProperty("@odata.context").GetString().Should().Be("https://api.example.com/v1/odata/$metadata");

        Assert.Throws<ArgumentException>(() => _rooted.ServiceRoot = new Uri("/odata", UriKind.Relative));
        Assert.Throws<ArgumentException>(() => _rooted.ServiceRoot = new Uri("ftp://example.com/odata"));
        Assert.Throws<ArgumentException>(() => _rooted.ServiceRoot = new Uri("https://example.com/odata?x=1"));
        _rooted.ServiceRoot.Should().Be(new Uri("https://api.example.com/v1/odata/"));
    }

    [Fact]
    public async Task The_slim_builder_rejects_hosts_outside_AllowedHosts()
    {
        // What the native sample relies on besides relative URLs: CreateSlimBuilder wires host filtering.
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration["AllowedHosts"] = "localhost;127.0.0.1";
        await using var app = builder.Build();
        app.MapODataService("/odata");
        await app.StartAsync();
        using var client = app.GetTestClient();
        (await client.GetAsync("http://localhost/odata")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("http://attacker.example/odata")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Lookup_by_key_returns_the_entity_or_404()
    {
        _results = s => [Page((7, "g"))];
        var (status, _, json, _) = await GetAsync("/odata/Orders(7)?$select=Id,Name");
        status.Should().Be(HttpStatusCode.OK);
        json.GetRawText().Should().Be("""{"@odata.context":"/odata/$metadata#Orders(Id,Name)/$entity","Id":7,"Name":"g"}""");

        _results = s => [Page()];
        (status, _, json, _) = await GetAsync("/odata/Orders(8)");
        status.Should().Be(HttpStatusCode.NotFound);
        json.GetProperty("error").GetProperty("code").GetString().Should().Be("NotFound");
    }

    [Fact]
    public async Task Count_segment_is_plain_text()
    {
        _results = s => [Table.Count(42)];
        var response = await _client.GetAsync("/odata/Orders/$count?$filter=Id gt 1");
        response.Content.Headers.ContentType!.MediaType.Should().Be("text/plain");
        (await response.Content.ReadAsStringAsync()).Should().Be("42");
    }

    [Fact]
    public async Task Expansions_nest_children_under_their_parents()
    {
        // Lines(Id) by order, Customer(Name) by customer id, then the page (Id, customer_id).
        _results = s =>
        [
            Table.Of(["id", "order_id", "oa_rn"], [typeof(int), typeof(int), typeof(long)], [11, 1, 1L], [12, 1, 2L], [21, 2, 1L]),
            Table.Of(["name", "id"], [typeof(string), typeof(int)], ["Acme", 5]),
            Table.Of(["id", "customer_id"], [typeof(int), typeof(int)], [1, 5], [2, null], [3, 9]),
        ];
        var (status, _, json, _) = await GetAsync("/odata/Orders?$select=Id&$expand=Lines($select=Id),Customer($select=Name)");
        status.Should().Be(HttpStatusCode.OK);
        json.GetProperty("value").GetRawText().Should().Be(
            """[{"Id":1,"Lines":[{"Id":11},{"Id":12}],"Customer":{"Name":"Acme"}},{"Id":2,"Lines":[{"Id":21}],"Customer":null},{"Id":3,"Lines":[],"Customer":null}]""");
        json.GetProperty("@odata.context").GetString().Should().Be("/odata/$metadata#Orders(Id,Lines(Id),Customer(Name))");
    }

    [Fact]
    public async Task Nested_count_and_paging_keep_the_count_rows_out_of_the_page()
    {
        // $skip=1;$top=1;$count=true: row 1 of each order only carries the count.
        _results = s =>
        [
            Table.Of(["id", "order_id", "oa_rn", "oa_cnt"], [typeof(int), typeof(int), typeof(long), typeof(long)], [11, 1, 1L, 2L], [12, 1, 2L, 2L], [21, 2, 1L, 1L]),
            Table.Of(["id"], [typeof(int)], [1], [2]),
        ];
        var (_, _, json, _) = await GetAsync("/odata/Orders?$select=Id&$expand=Lines($select=Id;$skip=1;$top=1;$count=true)");
        json.GetProperty("value").GetRawText().Should().Be("""[{"Id":1,"Lines@odata.count":2,"Lines":[{"Id":12}]},{"Id":2,"Lines@odata.count":1,"Lines":[]}]""");
    }

    [Theory]
    [InlineData("/odata/Orders?$filter=Name eq 'abc", 400, "SyntaxError", "$filter")]
    [InlineData("/odata/Orders?$filter=Nope eq 1", 400, "UnknownProperty", "$filter")]
    [InlineData("/odata/Orders?$top=1&top=2", 400, "DuplicateQueryOption", "top")]
    [InlineData("/odata/Orders?$top=1&$top=2", 400, "DuplicateQueryOption", "$top")]
    [InlineData("/odata/Orders?$filter=Name%20eq%20'a%00b'", 400, "InvalidLiteral", "$filter")]
    [InlineData("/odata/Orders?$search=x", 400, "NotSupported", "$search")]
    [InlineData("/odata/Orders(abc)", 400, "InvalidKey", "key")]
    [InlineData("/odata/Bare?$expand=Lines", 501, "NotImplemented", "Lines")]
    [InlineData("/odata/Tenantless", 400, "MissingTenant", null)]
    public async Task Client_mistakes_are_OData_errors_with_their_status(string url, int status, string code, string? target)
    {
        var (actual, type, json, _) = await GetAsync(url);
        ((int)actual).Should().Be(status);
        type.Should().Be("application/json; odata.metadata=minimal");
        var error = json.GetProperty("error");
        error.GetProperty("code").GetString().Should().Be(code);
        error.GetProperty("message").GetString().Should().NotBeNullOrEmpty();
        if (target is null)
        {
            error.TryGetProperty("target", out _).Should().BeFalse();
        }
        else
        {
            error.GetProperty("target").GetString().Should().Be(target);
        }

        _dialect.Executed.Should().BeEmpty("nothing reaches the database");
    }

    [Fact]
    public async Task A_long_query_string_is_rejected_before_parsing()
    {
        var (status, _, json, _) = await GetAsync("/odata/Orders?$filter=Name eq '" + new string('x', 5000) + "'");
        status.Should().Be(HttpStatusCode.BadRequest);
        json.GetProperty("error").GetProperty("code").GetString().Should().Be("LimitExceeded");
    }

    [Fact]
    public async Task A_data_error_from_the_database_is_a_400_and_any_other_failure_a_500_OData_error()
    {
        _results = s => throw new FakeDataError();
        var (status, _, json, _) = await GetAsync("/odata/Orders?$filter=Total div Id gt 1");
        status.Should().Be(HttpStatusCode.BadRequest);
        json.GetProperty("error").GetProperty("code").GetString().Should().Be("DataError");

        _results = s => throw new InvalidOperationException("the database went away");
        (status, _, json, _) = await GetAsync("/odata/Orders");
        status.Should().Be(HttpStatusCode.InternalServerError);
        json.GetProperty("error").GetProperty("code").GetString().Should().Be("ServerError");
        json.GetProperty("error").GetProperty("message").GetString().Should().Be("The request failed on the server.");
    }

    [Fact]
    public async Task A_command_timeout_is_a_503_logged_as_one_warning_line()
    {
        // 210f450: a generic 500, logged at Error with the whole stack trace, for every request that timed out.
        _results = s => throw new FakeTimeout();
        var (status, _, json, _) = await GetAsync("/odata/Orders?$filter=Name ne 'x'");
        status.Should().Be(HttpStatusCode.ServiceUnavailable);
        json.GetProperty("error").GetProperty("code").GetString().Should().Be("QueryTimeout");
        json.GetProperty("error").GetProperty("message").GetString().Should().Be("The query took longer than the service allows; ask for less (a narrower $filter, a smaller $top, fewer $expand).");
        var entry = _logs.Where(l => l.Level >= LogLevel.Warning).Should().ContainSingle("one line, and nothing at Error").Subject;
        entry.Level.Should().Be(LogLevel.Warning);
        entry.Exception.Should().BeNull("no stack trace");
        entry.Message.Should().Be("OData request for Orders answered 503 QueryTimeout: Execution Timeout Expired.");

        var rows = Assert.ThrowsAsync<ODataException>(() => new Sources(new FakeSession(), _dialect).All(ODataQuery.Parse<TOrder>("$select=Id")).ToListAsync());
        (await rows).Status.Should().Be(503);
    }

    [Fact]
    public async Task A_501_tells_the_client_no_base_query_name_and_logs_the_details()
    {
        // 210f450 answered "Test.Data.Orders and Test.Data.Lines both start with WITH …": internal method names.
        var (status, _, json, _) = await GetAsync("/rooted/Ctes?$expand=Lines");
        status.Should().Be(HttpStatusCode.NotImplemented);
        var message = json.GetProperty("error").GetProperty("message").GetString();
        message.Should().Be("This endpoint can't compose this request; the service's log has the details.");
        var entry = _logs.Where(l => l.Level >= LogLevel.Warning).Should().ContainSingle("one line, and nothing at Error").Subject;
        (entry.Level, entry.Exception).Should().Be((LogLevel.Warning, (Exception?)null));
        entry.Message.Should().StartWith("OData request for Ctes answered 501 NotImplemented: Test.Data.").And.ContainAll("Test.Data.Orders", "Test.Data.Lines", "both start with WITH");
    }

    [Fact]
    public async Task The_request_abort_token_reaches_the_database_call()
    {
        using var cts = new CancellationTokenSource();
        _results = s =>
        {
            cts.Cancel();   // the client gives up while the query runs
            return [Page((1, "a"))];
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _client.GetAsync("/odata/Orders?$select=Id,Name", cts.Token));
        var token = _dialect.Tokens.Should().ContainSingle().Subject;
        for (var i = 0; i < 100 && !token.IsCancellationRequested; i++)
        {
            await Task.Delay(20);
        }

        token.IsCancellationRequested.Should().BeTrue("the executor passes HttpContext.RequestAborted to the database");
    }

    [Fact]
    public async Task Without_HTTP_ToListAsync_materializes_the_page_with_Read()
    {
        _results = s => [Page((1, "a"), (2, "b"))];
        var q = ODataQuery.Parse<TOrder>("?$select=Id,Name&$filter=Name ne 'x'&$top=2");
        var rows = await new Sources(new FakeSession(), _dialect).All(q).ToListAsync();
        rows.Select(r => (r.Id, r.Name, r.Total)).Should().Equal((1, "a", 0m), (2, "b", 0m));
        _dialect.Executed.Last().Should().ContainSingle().Which.Sql.Should().EndWith("LIMIT $3");

        foreach (var (query, target) in new[] { ("$expand=Lines", "$expand"), ("$count=true", "$count"), ("$apply=aggregate($count as C)", "$apply") })
        {
            var e = await Assert.ThrowsAsync<ODataException>(() => new Sources(new FakeSession(), _dialect).All(ODataQuery.Parse<TOrder>(query)).ToListAsync());
            (e.Code, e.Target).Should().Be(("NotSupported", target));
        }
    }

    [Fact]
    public async Task Grouped_output_writes_values_by_kind_and_enums_by_name()
    {
        _results = s =>
        [
            Table.Of(["g0", "g1", "a0", "a1"], [typeof(int), typeof(short), typeof(decimal), typeof(long)], [1, (short)5, 10.5m, 2L], [3, (short)0, null, 1L]),
        ];
        var (_, _, json, _) = await GetAsync("/odata/Orders?$apply=groupby((Status,Flags),aggregate(Total with sum as S,$count as C))");
        json.GetProperty("value").GetRawText().Should().Be("""[{"Status":"Paid","Flags":"Gift,Fragile","S":10.5,"C":2},{"Status":"Cancelled","Flags":"None","S":null,"C":1}]""");
    }
}
