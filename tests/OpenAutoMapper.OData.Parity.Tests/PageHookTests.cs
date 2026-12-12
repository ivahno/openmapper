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
                keys.Add((page.EntitySet, page.Keys.Select(k => (int)k.Value).ToArray()));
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
}
