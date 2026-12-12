using System.Net;
using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenAutoMapper.Sql.Postgres;
using Xunit;

namespace OpenAutoMapper.OData.Tests;

/// <summary>
/// <see cref="ODataEntitySetOptions.OnPageWritten"/> (1.4.0 S2) over canned rows: the keys are the payload's top-level
/// rows, read even when $select leaves the key out; it runs once per 200 of a collection or a lookup, before the body
/// is sent; never for $count, $apply or errors; and what it throws leaves the response as it was.
/// </summary>
public sealed class PageHookTests : IAsyncLifetime, IDisposable
{
    private readonly List<ODataPageContext> _pages = [];
    private readonly List<bool> _started = [];
    private readonly List<string?> _users = [];
    private readonly List<(LogLevel Level, string Message, Exception? Exception)> _logs = [];
    private WebApplication _app = null!;
    private HttpClient _client = null!;
    private CannedDialect _dialect = null!;
    private Exception? _throw;
    private bool _abort;
    private readonly SemaphoreSlim _finished = new(0);

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(new ListLogger(_logs));
        builder.Services.AddScoped<FakeSession>();
        _app = builder.Build();
        _app.Use(async (ctx, next) =>
        {
            // The server side's end of each request: an aborted request's client returns before it.
            try
            {
                await next(ctx);
            }
            finally
            {
                _finished.Release();
            }
        });
        _app.Use((ctx, next) =>
        {
            ctx.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("name", "ann")], "test"));
            return next(ctx);
        });
        _dialect = new CannedDialect(PostgresDialect.Instance, s => CannedRows.Answer(s));
        var options = new ODataEntitySetOptions
        {
            OnPageWritten = (page, ct) =>
            {
                _pages.Add(page);
                _started.Add(page.HttpContext.Response.HasStarted);
                _users.Add(page.HttpContext.User.FindFirst("name")?.Value);
                if (_abort)
                {
                    page.HttpContext.Abort();
                }

                return _throw is { } e ? ValueTask.FromException(e) : ValueTask.CompletedTask;
            },
        };
        Sources For(FakeSession s) => new(s, _dialect);
        _app.MapODataService<FakeSession>("/odata", new ODataServiceOptions { Limits = new ODataLimits { PageSize = 2 } })
            .MapEntitySet("Orders", (s, user) => For(s).Orders(), options)
            .MapEntitySet("Lines", s => For(s).Lines())
            .MapEntitySet("Products", s => For(s).Products())
            .MapEntitySet("Customers", (s, user, ctx) => For(s).Customers(), options);
        _app.MapODataService<FakeSession>("/plain", new ODataServiceOptions { Limits = new ODataLimits { PageSize = 2 } })
            .MapEntitySet("Orders", s => For(s).Orders()).MapEntitySet("Lines", s => For(s).Lines())
            .MapEntitySet("Products", s => For(s).Products()).MapEntitySet("Customers", s => For(s).Customers());
        await _app.StartAsync();
        _client = _app.GetTestClient();
    }

    public void Dispose() => _finished.Dispose();

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
    }

    private async Task<(HttpStatusCode Status, string Body)> GetAsync(string url)
    {
        using var response = await _client.GetAsync(new Uri(url.Replace(" ", "%20", StringComparison.Ordinal), UriKind.Relative));
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static int[] Ids(string body, string member = "Id")
    {
        using var json = JsonDocument.Parse(body);
        return json.RootElement.GetProperty("value").EnumerateArray().Select(r => r.GetProperty(member).GetInt32()).ToArray();
    }

    [Theory]
    [InlineData("$select=Id,Name&$orderby=Name desc")]
    [InlineData("$select=Name&$orderby=Name desc")]
    [InlineData("$orderby=Name desc&$count=true")]
    public async Task The_keys_are_the_written_rows_in_order_also_when_select_leaves_the_key_out(string query)
    {
        var (status, body) = await GetAsync("/odata/Orders?" + query);
        status.Should().Be(HttpStatusCode.OK);
        var (_, withIds) = await GetAsync("/odata/Orders?$select=Id&" + query.Replace("$select=Id,Name&", "", StringComparison.Ordinal).Replace("$select=Name&", "", StringComparison.Ordinal));
        var page = _pages[0];
        page.EntitySet.Should().Be("Orders");
        page.Keys.Select(k => (int)k.Value!).Should().Equal(Ids(withIds)).And.HaveCount(2, "the page size is 2: the third row read only tells a next page exists");
        _users[0].Should().Be("ann");
        _started[0].Should().BeFalse("the hook runs before the body is sent");
        if (!query.Contains("Id", StringComparison.Ordinal) && query.Contains("$select", StringComparison.Ordinal))
        {
            body.Should().NotContain("\"Id\"", "a key read for the hook isn't written");
        }
    }

    [Fact]
    public async Task Without_a_hook_the_key_isnt_read_and_with_one_it_is_added_after_the_selected_columns()
    {
        await GetAsync("/plain/Orders?$select=Name");
        _dialect.Executed[^1].Single().Sql.Should().StartWith("SELECT q.\"name\" FROM (");
        await GetAsync("/odata/Orders?$select=Name");
        _dialect.Executed[^1].Single().Sql.Should().StartWith("SELECT q.\"name\", q.\"id\" FROM (");
        await GetAsync("/odata/Orders?$select=Id,Name");
        await GetAsync("/plain/Orders?$select=Id,Name");
        _dialect.Executed[^1].Single().Sql.Should().Be(_dialect.Executed[^2].Single().Sql, "a selected key isn't read twice");

        // Sequential unless the hook's key is a selected column, which the writer reads before the key is taken.
        _dialect.Behaviors.Clear();
        await GetAsync("/odata/Orders?$select=Name");
        await GetAsync("/odata/Orders?$select=Id,Name");
        await GetAsync("/plain/Orders?$select=Id,Name");
        _dialect.Behaviors.Select(b => b.HasFlag(System.Data.CommandBehavior.SequentialAccess)).Should().Equal(true, false, true);
        (await GetAsync("/odata/Orders?$select=Name")).Body.Should().Be((await GetAsync("/plain/Orders?$select=Name")).Body.Replace("/plain/", "/odata/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_lookup_has_one_key_and_expanded_rows_are_not_keys()
    {
        (await GetAsync("/odata/Orders(2)?$select=Name")).Status.Should().Be(HttpStatusCode.OK);
        _pages.Single().Keys.Should().ContainSingle().Which.Value.Should().Be(1, "the canned rows answer any key with their first row");
        _pages.Clear();
        (await GetAsync("/odata/Customers?$expand=Orders($select=Id)")).Status.Should().Be(HttpStatusCode.OK);
        _pages.Single().Keys.Select(k => k.Value).Should().Equal(5, 9);
        _pages.Single().EntitySet.Should().Be("Customers");
    }

    [Theory]
    [InlineData("/odata/Orders/$count")]
    [InlineData("/odata/Orders?$apply=aggregate(Total with sum as S)")]
    [InlineData("/odata/Orders?$filter=Nope eq 1")]
    [InlineData("/odata/Orders?$top=0")]
    [InlineData("/odata/Lines")]
    public async Task It_isnt_called_for_count_apply_errors_or_sets_without_it_and_an_empty_page_has_no_keys(string url)
    {
        await GetAsync(url);
        if (url.EndsWith("$top=0", StringComparison.Ordinal))
        {
            _pages.Single().Keys.Should().BeEmpty();
        }
        else
        {
            _pages.Should().BeEmpty();
        }
    }

    [Fact]
    public async Task What_the_hook_throws_is_logged_and_the_response_is_sent_as_it_was()
    {
        var (_, before) = await GetAsync("/odata/Orders?$select=Id");
        _throw = new InvalidOperationException("audit store down");
        var (status, after) = await GetAsync("/odata/Orders?$select=Id");
        status.Should().Be(HttpStatusCode.OK);
        after.Should().Be(before);
        _logs.Should().ContainSingle(l => l.Level == LogLevel.Error && l.Exception is InvalidOperationException && l.Message.Contains("page hook of Orders", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_failure_after_the_client_has_gone_is_logged_and_its_cancellation_is_not()
    {
        _abort = true;
        _throw = new InvalidOperationException("audit store down");
        await Assert.ThrowsAnyAsync<Exception>(() => GetAsync("/odata/Orders?$select=Id"));
        (await _finished.WaitAsync(TimeSpan.FromSeconds(30))).Should().BeTrue();
        _logs.Should().ContainSingle(l => l.Level == LogLevel.Error && l.Exception is InvalidOperationException && l.Message.Contains("page hook of Orders", StringComparison.Ordinal));
        _logs.Clear();
        _throw = new OperationCanceledException();
        await Assert.ThrowsAnyAsync<Exception>(() => GetAsync("/odata/Orders?$select=Id"));
        (await _finished.WaitAsync(TimeSpan.FromSeconds(30))).Should().BeTrue();
        _logs.Should().NotContain(l => l.Level >= LogLevel.Warning);
    }

    [Fact]
    public void A_key_compares_by_value()
    {
        new ODataKey(1, "x").Should().Be(new ODataKey(1, "x"));
        new ODataKey(1, "x").GetHashCode().Should().Be(new ODataKey(1, "x").GetHashCode());
        new ODataKey(1, "x").Should().NotBe(new ODataKey(1, "y")).And.NotBe(new ODataKey(1));
        new ODataKey((object?)null).Value.Should().BeNull();
        new ODataKey((object?)null).Should().Be(new ODataKey((object?)null));
        var values = new object?[] { 7 };
        var key = new ODataKey(values);
        values[0] = 8;
        key.Value.Should().Be(7, "the key copies its values");
    }

    [Fact]
    public void The_options_overloads_check_their_arguments()
    {
        var odata = _app.MapODataService<FakeSession>("/args");
        Assert.Throws<ArgumentNullException>(() => odata.MapEntitySet("A", s => new Sources(s, _dialect).Orders(), null!));
        Assert.Throws<ArgumentNullException>(() => odata.MapEntitySet<TOrder>("B", (Func<FakeSession, Sql.SqlSource<TOrder>>)null!, new ODataEntitySetOptions()));
        new ODataKey([1, "x"]).ToString().Should().Be("1,x");
        Assert.Throws<InvalidOperationException>(() => new ODataKey([1, 2]).Value).Message.Should().Contain("more than one");
        Assert.Throws<InvalidOperationException>(() => new ODataKey().Value).Message.Should().Contain("no member");
        new ODataKey(null).Value.Should().BeNull("a null array is one null value");
    }
}
