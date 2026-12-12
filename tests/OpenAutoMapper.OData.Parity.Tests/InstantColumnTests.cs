using System.Globalization;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using OpenAutoMapper.Sql;
using OpenAutoMapper.Sql.Composition;
using OpenAutoMapper.Sql.Postgres;
using Xunit;

namespace OpenAutoMapper.OData.Parity.Tests;

/// <summary>A DateTime member over PostgreSQL's timestamptz (Npgsql reads it with Kind Utc): it holds instants.</summary>
[ODataEntity]
public sealed partial class InstantRow
{
    public int Id { get; init; }

    public DateTime Created { get; init; }
}

/// <summary>
/// Under a service time zone, a DateTime member whose column holds instants is written as the instant shown in the zone
/// (as Microsoft.AspNetCore.OData writes a Kind Utc value) and filtered as the instant (as without a zone). Microsoft's
/// filter compares such a value as wall-clock time instead, so the expected rows come from the fixture's data.
/// </summary>
[Collection(ParityGroup.Name)]
public sealed class InstantColumnTests(ParityFixture db)
{
    private static readonly SqlSourceDescription _instants = new(
        "Parity.Instants",
        new SqlTemplate(["SELECT r.id, r.created FROM parity_rows r"], []),
        [new("Id", "id", "integer", false), new("Created", "created", "timestamp with time zone", false)]);

    [ParityFact]
    public async Task A_timestamptz_DateTime_member_is_written_and_filtered_as_its_instant()
    {
        var la = ParityTests.Zones[1];
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddScoped(_ => new NpgsqlConnection(db.Postgres));
        builder.Services.AddScoped(sp => new PostgresSession(sp.GetRequiredService<NpgsqlConnection>()));
        await using var app = builder.Build();
        app.MapODataService<PostgresSession>("/odata", new ODataServiceOptions { DateTimeZone = la })
            .MapEntitySet("Instants", s => new SqlSource<InstantRow>(s, PostgresDialect.Instance, _instants, []));
        await app.StartAsync();
        using var client = app.GetTestClient();

        var from = new DateTimeOffset(2026, 12, 11, 0, 0, 0, TimeSpan.FromHours(-8));
        using var response = await client.GetAsync(new Uri("/odata/Instants?$filter=Created ge 2026-12-11T00:00:00-08:00 and Created lt now()&$orderby=Id".Replace(" ", "%20", StringComparison.Ordinal), UriKind.Relative));
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var rows = json.RootElement.GetProperty("value").EnumerateArray().ToArray();

        var expected = db.Rows.Where(r => r.Created >= from && r.Created < DateTimeOffset.UtcNow).OrderBy(r => r.Id).ToArray();
        rows.Select(r => r.GetProperty("Id").GetInt32()).Should().Equal(expected.Select(r => r.Id));
        foreach (var (row, source) in rows.Zip(expected))
        {
            var written = DateTimeOffset.Parse(row.GetProperty("Created").GetString()!, CultureInfo.InvariantCulture);
            written.Should().Be(source.Created, "the same instant");
            written.Offset.Should().Be(la.GetUtcOffset(source.Created), "shown at the zone's offset");
        }

        await app.StopAsync();
    }
}
