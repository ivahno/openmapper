using System.Data;
using System.Globalization;
using System.Net;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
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
    private readonly List<(LogLevel Level, string Message, Exception? Exception)> _logs = [];

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(new ListLogger(_logs));
        builder.Services.AddScoped<FakeSession>();
        _app = builder.Build();
        _app.Use(WithTenantHeader);
        _dialect = new CannedDialect(PostgresDialect.Instance, s => _results(s));
        MapAll(_app.MapODataService<FakeSession>("/odata/"));
        MapAll(_app.MapODataService<FakeSession>("/rooted", serviceRoot: new Uri("https://api.example.com/v1/odata/")));
        MapAll(_app.MapODataService<FakeSession>("/ctes"), withCte: true);
        _app.MapODataService<FakeSession>("/tenantless").MapEntitySet("Tenantless", (s, user) =>
            user.FindFirst("tenant") is null ? throw new ODataException(400, "MissingTenant", "No tenant.") : SourcesFor(s, user).Products());

        // An endpoint of one's own, without the OData envelope.
        _app.MapGetWithODataErrors("/rows", async ctx =>
        {
            var query = ODataQuery.Parse<TOrder>(ctx.Request.QueryString.Value);
            var rows = await query.ApplyTo(SourcesFor(ctx.RequestServices.GetRequiredService<FakeSession>(), ctx.User).Orders()).ToListAsync(ctx.RequestAborted);
            await ctx.Response.WriteAsync(string.Join(",", rows.Select(r => r.Id)), ctx.RequestAborted);
        });
        await _app.StartAsync();
        _client = _app.GetTestClient();
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
    }

    /// <summary>Every view model of the tests, each the source of its navigations, with the tenant of the request's user.</summary>
    private void MapAll(ODataServiceBuilder<FakeSession> odata, bool withCte = false) => odata
        .MapEntitySet("Orders", (s, user) => SourcesFor(s, user).Orders(withCte: withCte))
        .MapEntitySet("Lines", (s, user) => SourcesFor(s, user).Lines(withCte: withCte))
        .MapEntitySet("Products", (s, user) => SourcesFor(s, user).Products())
        .MapEntitySet("Customers", (s, user) => SourcesFor(s, user).Customers());

    private Sources SourcesFor(FakeSession session, ClaimsPrincipal user) =>
        new(session, _dialect, int.Parse(user.FindFirst("tenant")?.Value ?? "1", CultureInfo.InvariantCulture));

    /// <summary>As the sample in development: an X-Tenant header becomes the user's tenant claim.</summary>
    private static Task WithTenantHeader(HttpContext ctx, RequestDelegate next)
    {
        if (ctx.Request.Headers["X-Tenant"] is [{ } tenant])
        {
            ctx.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("tenant", tenant)], "X-Tenant"));
        }

        return next(ctx);
    }

    private static DataTable Page(params (int Id, string Name)[] rows) =>
        Table.Of(["id", "name"], [typeof(int), typeof(string)], rows.Select(r => new object?[] { r.Id, r.Name }).ToArray());

    private async Task<(HttpStatusCode Status, string ContentType, JsonElement Json, HttpResponseMessage Response)> GetAsync(string url, string? prefer = null, string? tenant = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (prefer is not null)
        {
            request.Headers.Add("Prefer", prefer);
        }

        if (tenant is not null)
        {
            request.Headers.Add("X-Tenant", tenant);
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
        json.GetProperty("value").EnumerateArray().Select(v => v.GetProperty("name").GetString()).Should().Equal("Orders", "Lines", "Products", "Customers");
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
        sets.Select(s => s.Attribute("Name")!.Value).Should().Equal("Orders", "Lines", "Products", "Customers");
        sets[0].Elements(edm + "NavigationPropertyBinding").Select(b => (b.Attribute("Path")!.Value, b.Attribute("Target")!.Value)).Should().Equal(("Lines", "Lines"), ("Customer", "Customers"));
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

        Assert.Throws<ArgumentException>(() => _app.MapODataService<FakeSession>("/x", serviceRoot: new Uri("/odata", UriKind.Relative)));
        Assert.Throws<ArgumentException>(() => _app.MapODataService<FakeSession>("/x", serviceRoot: new Uri("ftp://example.com/odata")));
        Assert.Throws<ArgumentException>(() => _app.MapODataService<FakeSession>("/x", serviceRoot: new Uri("https://example.com/odata?x=1")));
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
        app.MapODataService<FakeSession>("/odata");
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
    [InlineData("/tenantless/Tenantless", 400, "MissingTenant", null)]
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

        var rows = Assert.ThrowsAsync<ODataException>(() => ODataQuery.Parse<TOrder>("$select=Id").ApplyTo(new Sources(new FakeSession(), _dialect).Orders()).ToListAsync());
        (await rows).Status.Should().Be(503);
    }

    [Fact]
    public async Task A_501_tells_the_client_no_base_query_name_and_logs_the_details()
    {
        // 210f450 answered "Test.Data.Orders and Test.Data.Lines both start with WITH …": internal method names.
        var (status, _, json, _) = await GetAsync("/ctes/Orders?$expand=Lines");
        status.Should().Be(HttpStatusCode.NotImplemented);
        var message = json.GetProperty("error").GetProperty("message").GetString();
        message.Should().Be("This endpoint can't compose this request; the service's log has the details.");
        var entry = _logs.Where(l => l.Level >= LogLevel.Warning).Should().ContainSingle("one line, and nothing at Error").Subject;
        (entry.Level, entry.Exception).Should().Be((LogLevel.Warning, (Exception?)null));
        entry.Message.Should().StartWith("OData request for Orders answered 501 NotImplemented: Test.Data.").And.ContainAll("Test.Data.Orders", "Test.Data.Lines", "both start with WITH");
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
        var rows = await q.ApplyTo(new Sources(new FakeSession(), _dialect).Orders()).ToListAsync();
        rows.Select(r => (r.Id, r.Name, r.Total)).Should().Equal((1, "a", 0m), (2, "b", 0m));
        _dialect.Executed.Last().Should().ContainSingle().Which.Sql.Should().EndWith("LIMIT $3");

        foreach (var (query, target) in new[] { ("$expand=Lines", "$expand"), ("$count=true", "$count"), ("$apply=aggregate($count as C)", "$apply"), ("$filter=Lines/any()", "$filter") })
        {
            var e = await Assert.ThrowsAsync<ODataException>(() => ODataQuery.Parse<TOrder>(query).ApplyTo(new Sources(new FakeSession(), _dialect).Orders()).ToListAsync());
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

    [Theory]
    [InlineData("7")]
    [InlineData("8")]
    public async Task Every_base_query_of_a_nested_expand_and_of_nested_any_all_filters_by_the_users_tenant(string tenant)
    {
        // Navigations read their target type's entity set, built for the request's session and user: the customers'
        // orders and the orders' lines (nested $expand), and orders and lines again inside any/all.
        _results = s => s.Select(_ => Table.Of(["id"], [typeof(int)])).ToArray();
        var (status, _, _, _) = await GetAsync(
            "/odata/Customers?$select=Id&$expand=Orders($select=Id;$expand=Lines($select=Id))&$filter=Orders/any(o: o/Lines/any(l: l/Qty gt 1))", tenant: tenant);
        status.Should().Be(HttpStatusCode.OK);

        var statements = _dialect.Executed.Last();
        var all = string.Join("\n", statements.Select(s => s.Sql));
        Regex.Count(all, "FROM orders o ").Should().BeGreaterThanOrEqualTo(2, "orders are expanded and filtered through any");
        Regex.Count(all, "FROM lines l ").Should().BeGreaterThanOrEqualTo(2, "lines are expanded and filtered through any");
        foreach (var statement in statements)
        {
            var bases = Regex.Matches(statement.Sql, @"FROM (orders o|lines l|customers c) WHERE \w\.tenant_id = \$(\d+)");
            bases.Should().HaveCount(Regex.Count(statement.Sql, "FROM (orders|lines|customers) "), "every base query of a tenant's table keeps its filter");
            foreach (Match b in bases)
            {
                var parameter = (Npgsql.NpgsqlParameter<int>)statement.Scope.Parameters[int.Parse(b.Groups[2].Value, CultureInfo.InvariantCulture) - 1];
                parameter.TypedValue.ToString(CultureInfo.InvariantCulture).Should().Be(tenant, b.Value);
            }
        }
    }

    [Fact]
    public async Task A_view_model_or_a_name_mapped_twice_is_refused_when_it_is_mapped()
    {
        await using var app = NewApp();
        var odata = app.MapODataService<FakeSession>("/odata");
        odata.MapEntitySet("Products", (s, user) => SourcesFor(s, user).Products());

        Assert.Throws<InvalidOperationException>(() => odata.MapEntitySet("Catalog", (s, user) => SourcesFor(s, user).Products())).Message.Should().Be(
            "Test.TProduct is mapped twice on the OData service at '/odata', by entity sets 'Products' and 'Catalog'. Navigations to TProduct read the one "
            + "entity set mapped for it: map each view model once (for another view of the same rows, declare another view model).");
        Assert.Throws<InvalidOperationException>(() => odata.MapEntitySet("Products", (s, user) => SourcesFor(s, user).Orders()))
            .Message.Should().Be("Entity set 'Products' is mapped twice on the OData service at '/odata'.");
    }

    [Fact]
    public async Task A_navigation_to_a_type_no_entity_set_maps_is_the_startup_error_and_fails_the_endpoints()
    {
        const string Message = "Navigation 'TOrder.Lines' leads to Test.TLine. No entity set of the OData service at '/odata' maps TLine; map one, or mark the navigation [ODataIgnore].";
        var logs = new List<(LogLevel Level, string Message, Exception? Exception)>();
        await using var app = NewApp(logs);
        app.MapODataService<FakeSession>("/odata").MapEntitySet("Orders", (s, user) => SourcesFor(s, user).Orders());

        // The host logs it when the application has started, before any request.
        await app.StartAsync();
        var startup = logs.Should().ContainSingle(l => l.Level == LogLevel.Critical).Subject;
        startup.Exception!.InnerException.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Be(Message);

        // Building the endpoints (the first request) throws it, for every request until it is fixed.
        using var client = app.GetTestClient();
        (await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetAsync(new Uri("/odata", UriKind.Relative)))).Message.Should().Be(Message);
    }

    [Fact]
    public async Task Each_request_builds_its_navigation_sources_for_its_own_user()
    {
        _results = s => s.Select(_ => Table.Of(["id"], [typeof(int)])).ToArray();
        foreach (var tenant in new[] { "7", "8" })
        {
            (await GetAsync("/odata/Orders?$select=Id&$expand=Lines($select=Id),Customer($select=Id)&$filter=Lines/any(l: l/Qty gt 1)", tenant: tenant)).Status.Should().Be(HttpStatusCode.OK);
            foreach (var statement in _dialect.Executed.Last())
            {
                var bases = statement.Scope.Describe().Where(d => d.Parameter.IsBaseParameter)
                    .Select(d => ((Npgsql.NpgsqlParameter<int>)statement.Scope.Parameters[int.Parse(d.Placeholder[1..], CultureInfo.InvariantCulture) - 1]).TypedValue);
                bases.Should().NotBeEmpty().And.OnlyContain(v => v == int.Parse(tenant, CultureInfo.InvariantCulture), statement.Sql);
            }
        }
    }

    [Fact]
    public async Task An_endpoint_of_ones_own_gets_the_OData_error_handling()
    {
        _results = s => [Page((1, "a"), (2, "b"))];
        using (var response = await _client.GetAsync(new Uri("/rows?$select=Id,Name&$top=2", UriKind.Relative)))
        {
            (await response.Content.ReadAsStringAsync()).Should().Be("1,2");
        }

        var (status, type, json, _) = await GetAsync("/rows?$expand=Lines");
        ((int)status, type, json.GetProperty("error").GetProperty("code").GetString()).Should().Be((400, "application/json; odata.metadata=minimal", "NotSupported"));

        _results = s => throw new InvalidOperationException("the database went away");
        (status, _, json, _) = await GetAsync("/rows");
        ((int)status, json.GetProperty("error").GetProperty("code").GetString()).Should().Be((500, "ServerError"));
        _logs.Should().Contain(l => l.Level == LogLevel.Error && l.Message == "OData request for /rows failed." && l.Exception is InvalidOperationException);
    }

    private static WebApplication NewApp(List<(LogLevel Level, string Message, Exception? Exception)>? logs = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(new ListLogger(logs ?? []));
        builder.Services.AddScoped<FakeSession>();
        return builder.Build();
    }
}
