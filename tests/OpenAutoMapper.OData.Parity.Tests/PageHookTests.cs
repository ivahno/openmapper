using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using OpenAutoMapper.Sql;
using OpenAutoMapper.Sql.Composition;
using OpenAutoMapper.Sql.Postgres;
using OpenAutoMapper.Sql.SqlServer;
using Xunit;

namespace OpenAutoMapper.OData.Parity.Tests;

/// <summary>
/// The page hook (1.3.2 S2) on both databases: the key read for it, when $select leaves it out too. The canned readers
/// of the unit tests don't enforce CommandBehavior.SequentialAccess; SqlClient and Npgsql do.
/// </summary>
[Collection(ParityGroup.Name)]
public sealed class PageHookTests(ParityFixture db)
{
    [ParityFact]
    public async Task The_keys_match_the_rows_on_both_databases()
    {
        var keys = new List<(string Set, int[] Keys)>();
        var options = new ODataEntitySetOptions
        {
            OnPageWritten = (page, _) =>
            {
                keys.Add((page.EntitySet, page.Keys.Select(k => (int)k.Value!).ToArray()));
                return ValueTask.CompletedTask;
            },
        };
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddScoped(_ => new SqlConnection(db.SqlServer));
        builder.Services.AddScoped(sp => new SqlServerSession(sp.GetRequiredService<SqlConnection>()));
        builder.Services.AddScoped(_ => new NpgsqlConnection(db.Postgres));
        builder.Services.AddScoped(sp => new PostgresSession(sp.GetRequiredService<NpgsqlConnection>()));
        await using var app = builder.Build();
        app.MapODataService<SqlServerSession>("/ms").MapEntitySet("Rows", s => new SqlSource<ParityRow>(s, SqlServerDialect.Instance, ParityHosts.SqlServerRows, []), options);
        app.MapODataService<PostgresSession>("/pg").MapEntitySet("Rows", s => new SqlSource<ParityRow>(s, PostgresDialect.Instance, ParityHosts.PostgresRows, []), options);
        await app.StartAsync();
        using var client = app.GetTestClient();
        foreach (var provider in new[] { "ms", "pg" })
        {
            keys.Clear();
            using var withIds = JsonDocument.Parse(await client.GetStringAsync(new Uri($"/{provider}/Rows?$select=Id&$orderby=Stamp%20desc&$top=5", UriKind.Relative)));
            using var response = await client.GetAsync(new Uri($"/{provider}/Rows?$select=Name&$orderby=Stamp%20desc&$top=5", UriKind.Relative));
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            (await response.Content.ReadAsStringAsync()).Should().NotContain("\"Id\"");
            keys[1].Keys.Should().Equal(withIds.RootElement.GetProperty("value").EnumerateArray().Select(r => r.GetProperty("Id").GetInt32()), provider);
            keys[1].Keys.Should().HaveCount(5);
        }

        await app.StopAsync();
    }

    [ParityFact]
    public async Task A_NULL_key_is_a_null_value_and_the_response_a_200_on_both_databases()
    {
        // A view whose key can be NULL (a LEFT JOIN, a UNION): the row is written as without a hook, its key is null.
        static SqlSourceDescription Nulled(SqlSourceDescription d) => new(d.Name,
            new SqlTemplate([d.Sql.Segments[0].Replace("SELECT r.id,", "SELECT CASE WHEN r.id % 2 = 0 THEN NULL ELSE r.id END AS id,", StringComparison.Ordinal)], []),
            d.Columns);
        var keys = new List<int?[]>();
        var options = new ODataEntitySetOptions
        {
            OnPageWritten = (page, _) =>
            {
                keys.Add(page.Keys.Select(k => (int?)k.Value).ToArray());
                return ValueTask.CompletedTask;
            },
        };
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddScoped(_ => new SqlConnection(db.SqlServer));
        builder.Services.AddScoped(sp => new SqlServerSession(sp.GetRequiredService<SqlConnection>()));
        builder.Services.AddScoped(_ => new NpgsqlConnection(db.Postgres));
        builder.Services.AddScoped(sp => new PostgresSession(sp.GetRequiredService<NpgsqlConnection>()));
        await using var app = builder.Build();
        var ms = Nulled(ParityHosts.SqlServerRows);
        var pg = Nulled(ParityHosts.PostgresRows);
        app.MapODataService<SqlServerSession>("/ms").MapEntitySet("Rows", s => new SqlSource<ParityRow>(s, SqlServerDialect.Instance, ms, []), options);
        app.MapODataService<PostgresSession>("/pg").MapEntitySet("Rows", s => new SqlSource<ParityRow>(s, PostgresDialect.Instance, pg, []), options);
        app.MapODataService<SqlServerSession>("/ms-plain").MapEntitySet("Rows", s => new SqlSource<ParityRow>(s, SqlServerDialect.Instance, ms, []));
        app.MapODataService<PostgresSession>("/pg-plain").MapEntitySet("Rows", s => new SqlSource<ParityRow>(s, PostgresDialect.Instance, pg, []));
        await app.StartAsync();
        using var client = app.GetTestClient();
        foreach (var provider in new[] { "ms", "pg" })
        {
            foreach (var select in new[] { "Name", "Id,Name" })
            {
                keys.Clear();
                var query = $"Rows?$select={select}&$orderby=Stamp%20desc,Name&$top=6";
                using var hooked = await client.GetAsync(new Uri($"/{provider}/{query}", UriKind.Relative));
                hooked.StatusCode.Should().Be(HttpStatusCode.OK, $"{provider} {select}");
                var plain = await client.GetStringAsync(new Uri($"/{provider}-plain/{query}", UriKind.Relative));
                (await hooked.Content.ReadAsStringAsync()).Should().Be(plain.Replace($"/{provider}-plain/", $"/{provider}/", StringComparison.Ordinal));
                using var withIds = JsonDocument.Parse(await client.GetStringAsync(new Uri($"/{provider}-plain/Rows?$select=Id&$orderby=Stamp%20desc,Name&$top=6", UriKind.Relative)));
                var expected = withIds.RootElement.GetProperty("value").EnumerateArray()
                    .Select(r => r.GetProperty("Id").ValueKind == JsonValueKind.Null ? (int?)null : r.GetProperty("Id").GetInt32()).ToArray();
                expected.Should().Contain((int?)null).And.Contain(v => v != null, "the rows mix NULL and non-NULL keys");
                keys.Single().Should().Equal(expected, $"{provider} {select}");
            }
        }

        await app.StopAsync();
    }
}
