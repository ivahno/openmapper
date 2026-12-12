using System.Globalization;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.TestHost;
using Xunit;

namespace OpenAutoMapper.OData.Parity.Tests;

/// <summary>
/// Where the stacks differ on purpose (measured against Microsoft.AspNetCore.OData 9.7.0 over in-memory rows), pinned so
/// a change on either side shows.
/// </summary>
[Collection(ParityGroup.Name)]
public sealed class KnownDifferenceTests(ParityFixture db)
{
    [ParityFact]
    public async Task In_on_a_DateTime_member_converts_each_literal_where_Microsoft_fails()
    {
        var la = ParityTests.Zones[1];
        await using var microsoft = await ParityHosts.MicrosoftAsync(db.Rows, la);
        await using var ours = await ParityHosts.OursAsync(db, ParityTests.Zones);
        using var ms = microsoft.GetTestClient();
        using var us = ours.GetTestClient();

        // Microsoft's in-memory binder throws (InvalidCastException: DateTimeOffset to DateTime) while it writes the body.
        var failed = false;
        try
        {
            using var response = await ms.GetAsync(Url("/odata/Rows?$filter=Stamp in (2026-12-11T00:30:00-08:00, 2026-11-01T09:30:00Z)&$select=Id"));
            failed = response.StatusCode != HttpStatusCode.OK;
        }
        catch (HttpRequestException)
        {
            failed = true;
        }

        failed.Should().BeTrue("Microsoft.AspNetCore.OData 9.7.0 can't apply 'in' to a DateTime property; when it can, compare instead of pinning");

        // The same instants written with 'or': the rows 'in' must select.
        var expected = await IdsAsync(ms, "/odata/Rows?$filter=Stamp eq 2026-12-11T00:30:00-08:00 or Stamp eq 2026-11-01T09:30:00Z&$select=Id");
        expected.Should().Equal(1, 5);
        foreach (var provider in new[] { "ms", "pg" })
        {
            (await IdsAsync(us, $"/ours/{provider}/1/Rows?$filter=Stamp in (2026-12-11T00:30:00-08:00, 2026-11-01T09:30:00Z)&$select=Id")).Should().Equal(expected, provider);
        }
    }

    [ParityFact]
    public async Task A_DateTime_member_compared_with_a_DateTimeOffset_member_is_a_400_under_a_zone_as_on_Microsofts_stack()
    {
        await using var ours = await ParityHosts.OursAsync(db, ParityTests.Zones);
        using var us = ours.GetTestClient();
        for (var zone = 0; zone < ParityTests.Zones.Length; zone++)
        {
            await using var microsoft = await ParityHosts.MicrosoftAsync(db.Rows, ParityTests.Zones[zone]);
            using var ms = microsoft.GetTestClient();
            using var reference = await ms.GetAsync(Url("/odata/Rows?$filter=Stamp gt Created&$select=Id"));
            reference.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            foreach (var provider in new[] { "ms", "pg" })
            {
                using var response = await us.GetAsync(Url($"/ours/{provider}/{zone.ToString(CultureInfo.InvariantCulture)}/Rows?$filter=Stamp gt Created&$select=Id"));

                // In UTC the comparison runs, as in 1.3.1 (the no-change baseline).
                response.StatusCode.Should().Be(zone == 0 ? HttpStatusCode.OK : HttpStatusCode.BadRequest, $"{provider} in {ParityTests.Zones[zone].Id}");
            }
        }
    }

    [ParityFact]
    public async Task Ne_keeps_null_members_by_OData_rules_where_Microsofts_in_memory_null_propagation_drops_them()
    {
        await using var microsoft = await ParityHosts.MicrosoftAsync(db.Rows, TimeZoneInfo.Utc);
        await using var ours = await ParityHosts.OursAsync(db, ParityTests.Zones);
        using var ms = microsoft.GetTestClient();
        using var us = ours.GetTestClient();
        (await IdsAsync(ms, "/odata/Rows?$filter=Qty ne 3&$select=Id")).Should().NotContain([2, 7, 12]);
        foreach (var provider in new[] { "ms", "pg" })
        {
            (await IdsAsync(us, $"/ours/{provider}/0/Rows?$filter=Qty ne 3&$select=Id")).Should().Contain([2, 7, 12], "null ne 3 is true (OData 4.01 Part 2 §5.1.1.1.2, ADR 0004 D7)");
        }
    }

    [ParityFact]
    public async Task A_cast_of_a_member_is_a_400_where_Microsoft_casts_it()
    {
        // Out of scope for 1.3.2 (grid clients cast literals only); Microsoft.AspNetCore.OData evaluates it.
        await using var microsoft = await ParityHosts.MicrosoftAsync(db.Rows, TimeZoneInfo.Utc);
        await using var ours = await ParityHosts.OursAsync(db, ParityTests.Zones);
        using var ms = microsoft.GetTestClient();
        using var us = ours.GetTestClient();
        const string query = "$filter=cast(Stamp,Edm.DateTimeOffset) ge 2026-12-11T00:00:00Z&$select=Id";
        (await IdsAsync(ms, "/odata/Rows?" + query)).Should().NotBeEmpty();
        foreach (var provider in new[] { "ms", "pg" })
        {
            using var response = await us.GetAsync(Url($"/ours/{provider}/0/Rows?{query}"));
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await response.Content.ReadAsStringAsync()).Should().Contain("cast of a member or an expression");
        }
    }

    private static Uri Url(string url) => new(url.Replace(" ", "%20", StringComparison.Ordinal).Replace("+", "%2B", StringComparison.Ordinal), UriKind.Relative);

    private static async Task<int[]> IdsAsync(HttpClient client, string url)
    {
        using var response = await client.GetAsync(Url(url));
        response.StatusCode.Should().Be(HttpStatusCode.OK, url);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("value").EnumerateArray().Select(r => r.GetProperty("Id").GetInt32()).ToArray();
    }
}
