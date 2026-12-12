using System.Globalization;
using System.Text.Json;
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
/// <see cref="ODataServiceOptions.DateTimeZone"/> (1.3.2 M1), without a database: the literals and <c>now()</c> the
/// composer sends, the offsets the writer gives DateTime values at DST edges, and the zones a service refuses. The
/// parity suite (OpenAutoMapper.OData.Parity.Tests) runs the same against Microsoft.AspNetCore.OData on both databases.
/// </summary>
public sealed class TimeZoneTests
{
    private static readonly TimeZoneInfo _la = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
    private static readonly TimeZoneInfo _berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
    private static readonly TimeZoneInfo _kolkata = TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata");

    private static (string Sql, string Parameters) Sql(Sources src, string query, TimeZoneInfo? zone)
    {
        var (sql, ps) = Composer.Sql(src.All(Composer.Query<TOrder>(query, zone: zone)));
        return (sql, string.Join(", ", ps.Select(p => p.Placeholder + "=" + (p.Parameter.IsBaseParameter ? "base" : p.Parameter.Value + (p.Parameter.StoreType is null ? "" : " " + p.Parameter.StoreType)))));
    }

    [Theory]
    [InlineData("Stamp ge 2026-12-11T00:00:00-08:00 and Stamp lt 2026-12-12T00:00:00-08:00", "2026-12-11T00:00:00", "2026-12-12T00:00:00")]
    [InlineData("Stamp ge 2026-12-11T08:00:00Z and Stamp lt 2026-12-12T09:00:00+01:00", "2026-12-11T00:00:00", "2026-12-12T00:00:00")]
    [InlineData("Stamp gt 2026-11-01T08:30:00Z or Stamp lt 2026-11-01T09:30:00Z", "2026-11-01T01:30:00", "2026-11-01T01:30:00")]
    [InlineData("Stamp gt 2026-03-08T10:30:00Z or Stamp lt 2026-03-08T09:59:59Z", "2026-03-08T03:30:00", "2026-03-08T01:59:59")]
    public void A_DateTimeOffset_literal_compared_with_a_DateTime_member_is_the_zones_wall_clock_time(string filter, string first, string second)
    {
        foreach (var src in new[] { Sources.Postgres, Sources.SqlServer })
        {
            var (_, ps) = Sql(src, "$filter=" + filter + "&$select=Id", _la);
            ps.Should().Contain("=" + first + " ").And.Contain("=" + second + " ");
        }
    }

    [Fact]
    public void Literals_of_in_lists_and_parameter_aliases_are_converted_too()
    {
        var (_, ps) = Sql(Sources.SqlServer, "$filter=Stamp in (2026-12-11T00:30:00-08:00, 2026-12-11T15:00:00Z) or Stamp eq @d&@d=2026-06-01T12:00:00Z&$select=Id", _la);
        ps.Should().Be("@tenantId=base, @p1=2026-12-11T00:30:00 datetime2(7), @p2=2026-12-11T07:00:00 datetime2(7), @p3=2026-06-01T05:00:00 datetime2(7), @p4=101 int");
    }

    [Theory]
    [InlineData("$filter=Lines/any(l: l/Qty gt 1 and Stamp ge 2026-12-11T00:00:00-08:00)")]
    [InlineData("$apply=filter(Stamp ge 2026-12-11T00:00:00-08:00)/aggregate(Total with sum as Sum)")]
    [InlineData("$select=Id&$expand=Customer($expand=Orders($filter=Stamp ge 2026-12-11T00:00:00-08:00))")]
    public void Literals_are_converted_in_lambdas_apply_filters_and_expansions(string query)
    {
        foreach (var src in new[] { Sources.Postgres, Sources.SqlServer })
        {
            Sql(src, query, _la).Parameters.Should().Contain("=2026-12-11T00:00:00 ");
            Sql(src, query, null).Parameters.Should().Contain("=2026-12-11T08:00:00 ");
        }
    }

    [Fact]
    public void DateTimeOffset_members_and_date_parts_of_DateTime_members_are_unchanged()
    {
        const string q = "$filter=Created ge 2026-12-11T00:00:00-08:00 and year(Stamp) eq 2026 and hour(Stamp) eq 0 and date(Stamp) eq 2026-12-11&$select=Id";
        foreach (var src in new[] { Sources.Postgres, Sources.SqlServer })
        {
            Sql(src, q, _la).Should().Be(Sql(src, q, null));
        }
    }

    [Fact]
    public void A_zone_with_UTCs_rules_composes_as_without_a_zone()
    {
        var utc = TimeZoneInfo.FindSystemTimeZoneById("Etc/UTC");
        foreach (var q in new[] { "$filter=Stamp ge 2026-12-11T00:00:00-08:00", "$filter=Stamp lt now()", "$filter=Stamp gt Created" })
        {
            Sql(Sources.SqlServer, q, utc).Should().Be(Sql(Sources.SqlServer, q, null));
            Sql(Sources.Postgres, q, TimeZoneInfo.Utc).Should().Be(Sql(Sources.Postgres, q, null));
        }
    }

    [Fact]
    public void Now_compared_with_a_DateTime_member_is_the_servers_UTC_clock_plus_the_zones_offset_now()
    {
        // No zone id reaches the database: .NET gives the offset when the request is composed.
        var offset = ((int)_la.GetUtcOffset(DateTimeOffset.UtcNow).TotalSeconds).ToString(CultureInfo.InvariantCulture);
        var (ms, msParams) = Sql(Sources.SqlServer, "$filter=Stamp lt now() and Created lt now() and now() ge Stamp&$select=Id", _la);
        ms.Should().Contain("q.[stamp] < DATEADD(second, @p1, SYSUTCDATETIME())")
            .And.Contain("q.[created_at] < SYSDATETIMEOFFSET()")
            .And.Contain("DATEADD(second, @p2, SYSUTCDATETIME()) >= q.[stamp]");
        msParams.Should().Contain("@p1=" + offset + " ").And.Contain("@p2=" + offset + " ");

        var (pg, pgParams) = Sql(Sources.Postgres, "$filter=Stamp lt now()&$select=Id", _la);
        pg.Should().Contain("q.\"stamp\" < ((now() AT TIME ZONE 'UTC') + make_interval(secs => $2))");
        pgParams.Should().Contain("$2=" + offset);
    }

    [Fact]
    public void Now_takes_the_offset_the_zone_has_now_DST_included()
    {
        // In any month one of these is on daylight time, so a BaseUtcOffset would show.
        var zones = new[] { _la, TimeZoneInfo.FindSystemTimeZoneById("Australia/Sydney") };
        var differs = false;
        foreach (var zone in zones)
        {
            var offset = (int)zone.GetUtcOffset(DateTimeOffset.UtcNow).TotalSeconds;
            Sql(Sources.SqlServer, "$filter=Stamp lt now()&$select=Id", zone).Parameters.Should().Contain("@p1=" + offset.ToString(CultureInfo.InvariantCulture) + " ");
            differs |= offset != (int)zone.BaseUtcOffset.TotalSeconds;
        }

        differs.Should().BeTrue("one of the zones is on daylight time now");
    }

    [Fact]
    public void Min_and_max_of_a_DateTime_member_over_instants_compare_as_instants_too()
    {
        foreach (var (src, instant) in new[] { (Sources.Postgres, "timestamp with time zone"), (Sources.SqlServer, "datetimeoffset(7)") })
        {
            var orders = src.Orders(stampStoreType: instant);
            const string q = "$apply=groupby((Name),aggregate(Stamp with max as Last,Stamp with min as First))&$filter=Last ge 2026-12-11T00:00:00-08:00 and First lt now()";
            var zoned = Composer.Sql(src.All(Composer.Query<TOrder>(q, zone: _la), orders));
            var plain = Composer.Sql(src.All(Composer.Query<TOrder>(q), orders));
            (zoned.Sql, BaselineTests.Describe(zoned.Parameters)).Should().Be((plain.Sql, BaselineTests.Describe(plain.Parameters)), instant);
        }

        // Over wall-clock time the aggregate takes the zone, as the member does.
        var (sql, ps) = Sql(Sources.SqlServer, "$apply=groupby((Name),aggregate(Stamp with max as Last))&$filter=Last ge 2026-12-11T00:00:00-08:00 and Last lt now()", _la);
        ps.Should().Contain("=2026-12-11T00:00:00 ");
        sql.Should().Contain("DATEADD(second, ");
    }

    [Fact]
    public void A_DateTime_member_over_a_column_of_instants_compares_as_in_1_3_1()
    {
        // timestamptz read as DateTime (Kind Utc): literals are the instant and now() is now(), as without a zone.
        foreach (var (src, instant) in new[] { (Sources.Postgres, "timestamp with time zone"), (Sources.Postgres, "timestamptz"), (Sources.SqlServer, "datetimeoffset(7)") })
        {
            var orders = src.Orders(stampStoreType: instant);
            const string q = "$filter=Stamp ge 2026-12-11T00:00:00-08:00 and Stamp in (2026-12-11T00:30:00-08:00) and Stamp lt now()&$select=Id";
            var zoned = Composer.Sql(src.All(Composer.Query<TOrder>(q, zone: _la), orders));
            var plain = Composer.Sql(src.All(Composer.Query<TOrder>(q), orders));
            (zoned.Sql, BaselineTests.Describe(zoned.Parameters)).Should().Be((plain.Sql, BaselineTests.Describe(plain.Parameters)), instant);
        }
    }

    [Theory]
    [InlineData("Stamp gt Created")]
    [InlineData("Created le Stamp")]
    [InlineData("Lines/any(l: Stamp eq Created)")]
    public void Comparing_a_DateTime_member_with_a_DateTimeOffset_member_is_refused_under_a_zone(string filter)
    {
        var ex = Assert.Throws<ODataException>(() => Composer.Query<TOrder>("$filter=" + filter, zone: _la));
        (ex.Status, ex.Code).Should().Be((400, "NotSupported"));
        ex.Message.Should().Contain("Comparing a DateTime member (local time in America/Los_Angeles) with an Edm.DateTimeOffset value other than a literal or now()");
    }

    [Theory]
    [InlineData("America/Los_Angeles", "2026-12-11T23:30:00", "2026-12-11T23:30:00-08:00")]
    [InlineData("America/Los_Angeles", "2026-07-01T12:00:00", "2026-07-01T12:00:00-07:00")]
    [InlineData("America/Los_Angeles", "2026-03-08T02:30:00", "2026-03-08T02:30:00-08:00")]   // skipped by the spring change
    [InlineData("America/Los_Angeles", "2026-11-01T01:30:00.5", "2026-11-01T01:30:00.5-08:00")]   // repeated in the autumn
    [InlineData("Europe/Berlin", "2026-03-29T02:30:00", "2026-03-29T02:30:00+01:00")]
    [InlineData("Europe/Berlin", "2026-10-25T02:30:00", "2026-10-25T02:30:00+01:00")]
    [InlineData("Europe/Berlin", "2026-10-25T03:30:00", "2026-10-25T03:30:00+01:00")]
    [InlineData("Asia/Kolkata", "2026-06-01T12:00:00", "2026-06-01T12:00:00+05:30")]
    [InlineData("Asia/Kolkata", "0001-01-01T00:00:00", "0001-01-01T00:00:00+00:00")]   // +05:30 would leave DateTimeOffset's range
    [InlineData("America/Los_Angeles", "9999-12-31T23:59:59", "9999-12-31T23:59:59+00:00")]
    public void A_DateTime_of_kind_Unspecified_is_written_at_the_zones_offset(string zone, string stored, string written) =>
        Written(zone, DateTime.Parse(stored, CultureInfo.InvariantCulture, DateTimeStyles.None)).Should().Be(written);

    [Theory]
    [InlineData("America/Los_Angeles", "2026-12-11T08:00:00", "2026-12-11T00:00:00-08:00")]
    [InlineData("America/Los_Angeles", "2026-11-01T08:30:00", "2026-11-01T01:30:00-07:00")]
    [InlineData("America/Los_Angeles", "2026-11-01T09:30:00", "2026-11-01T01:30:00-08:00")]
    [InlineData("Asia/Kolkata", "2026-06-01T00:00:00", "2026-06-01T05:30:00+05:30")]
    [InlineData("America/Los_Angeles", "0001-01-01T03:00:00", "0001-01-01T03:00:00+00:00")]   // the zone's offset would leave the range: the instant at offset zero
    public void A_DateTime_of_kind_Utc_is_an_instant_shown_in_the_zone(string zone, string utc, string written)
    {
        // As Microsoft.AspNetCore.OData writes it, within DateTimeOffset's range; Npgsql reads timestamptz with Kind Utc.
        var value = DateTime.SpecifyKind(DateTime.Parse(utc, CultureInfo.InvariantCulture, DateTimeStyles.None), DateTimeKind.Utc);
        Written(zone, value).Should().Be(written);
        if (value.Year > 1900)
        {
            Written(zone, value.ToLocalTime()).Should().Be(written, "a Local value is the same instant");
        }
    }

    private static string Written(string zone, DateTime value)
    {
        var z = ODataTimeZone.From(TimeZoneInfo.FindSystemTimeZoneById(zone), nameof(zone))!;
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream))
        {
            w.WriteStartObject();
            z.WriteDateTime(w, JsonEncodedText.Encode("v"), value);
            w.WriteEndObject();
        }

        using var document = JsonDocument.Parse(stream.ToArray());
        return document.RootElement.GetProperty("v").GetString()!;
    }

    [Fact]
    public void Any_zone_works_custom_ones_too_and_a_null_zone_is_refused_at_MapODataService()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        using var app = builder.Build();
        Assert.Throws<ArgumentException>(() => app.MapODataService<FakeSession>("/z2", new ODataServiceOptions { DateTimeZone = null! })).ParamName.Should().Be("options");
        app.MapODataService<FakeSession>("/z3", new ODataServiceOptions { DateTimeZone = _kolkata });

        // No id is sent to the database, so a zone neither system knows by name works as well.
        var custom = TimeZoneInfo.CreateCustomTimeZone("Mars/Olympus", TimeSpan.FromHours(3), "Olympus", "Olympus");
        app.MapODataService<FakeSession>("/z1", new ODataServiceOptions { DateTimeZone = custom });
        Sql(Sources.SqlServer, "$filter=Stamp ge 2026-12-11T00:00:00Z and Stamp lt now()&$select=Id", custom).Parameters
            .Should().Contain("@p1=2026-12-11T03:00:00 datetime2(7)").And.Contain("@p2=10800 int");
        ODataTimeZone.From(TimeZoneInfo.CreateCustomTimeZone("Zulu", TimeSpan.Zero, "Zulu", "Zulu"), "zone").Should().BeNull("a zone with UTC's rules is no zone");
    }

    [Fact]
    public async Task Single_valued_and_interleaved_expansions_write_their_DateTime_values_in_the_zone()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddScoped<FakeSession>();
        await using var app = builder.Build();
        Func<IReadOnlyList<ComposedStatement>, System.Data.DataTable[]> answer = _ => [];
        var dialect = new CannedDialect(PostgresDialect.Instance, s => answer(s));
        Sources For(FakeSession s) => new(s, dialect);
        app.MapODataService<FakeSession>("/odata", new ODataServiceOptions { DateTimeZone = _la })
            .MapEntitySet("Orders", s => For(s).Orders()).MapEntitySet("Lines", s => For(s).Lines())
            .MapEntitySet("Products", s => For(s).Products()).MapEntitySet("Customers", s => For(s).Customers())
            .MapEntitySet("Shipments", s => For(s).Shipments());
        await app.StartAsync();
        using var client = app.GetTestClient();

        // Single-valued: Shipment -> Order (the order's Stamp, and the shipment's own At).
        answer = s =>
        [
            Table.Of(["id", "stamp"], [typeof(int), typeof(DateTime)], [1, new DateTime(2026, 7, 1, 12, 0, 0)]),
            Table.Of(["id", "order_id", "at"], [typeof(int), typeof(int), typeof(DateTime)], [10, 1, new DateTime(2026, 12, 11, 9, 0, 0)]),
        ];
        (await client.GetStringAsync(new Uri("/odata/Shipments?$expand=Order($select=Id,Stamp)", UriKind.Relative))).Should().Contain(
            "\"value\":[{\"Id\":10,\"OrderId\":1,\"At\":\"2026-12-11T09:00:00-08:00\",\"Order\":{\"Id\":1,\"Stamp\":\"2026-07-01T12:00:00-07:00\"}}]");

        // A collection whose rows come back interleaved by parent (the fallback for collations that interleave keys).
        answer = s =>
        [
            Table.Of(["id", "stamp", "customer_id", "oa_rn"], [typeof(int), typeof(DateTime), typeof(int), typeof(long)],
                [1, new DateTime(2026, 12, 1, 8, 0, 0), 5, 1L], [3, new DateTime(2026, 12, 3, 8, 0, 0), 9, 1L], [2, new DateTime(2026, 7, 2, 8, 0, 0), 5, 2L]),
            Table.Of(["id", "name"], [typeof(int), typeof(string)], [5, "Acme"], [9, "Zed"]),
        ];
        (await client.GetStringAsync(new Uri("/odata/Customers?$expand=Orders($select=Id,Stamp)", UriKind.Relative))).Should().Contain(
            "\"value\":[{\"Id\":5,\"Name\":\"Acme\",\"Orders\":[{\"Id\":1,\"Stamp\":\"2026-12-01T08:00:00-08:00\"},{\"Id\":2,\"Stamp\":\"2026-07-02T08:00:00-07:00\"}]},"
            + "{\"Id\":9,\"Name\":\"Zed\",\"Orders\":[{\"Id\":3,\"Stamp\":\"2026-12-03T08:00:00-08:00\"}]}]");
        await app.StopAsync();
    }

    [Fact]
    public async Task Payloads_under_a_zone_differ_from_the_baseline_only_in_DateTime_values()
    {
        var plain = await PayloadsAsync(null);
        var zoned = await PayloadsAsync(_la);
        zoned.Keys.Should().Equal(plain.Keys);
        foreach (var (url, body) in zoned)
        {
            // Same members in the same order; values equal except the DateTime ones (Stamp, and $apply's aggregate of it).
            Flatten(body).Select(p => p.Path).Should().Equal(Flatten(plain[url]).Select(p => p.Path), url);
            foreach (var ((path, value), (_, before)) in Flatten(body).Zip(Flatten(plain[url])))
            {
                if (path.EndsWith("Stamp", StringComparison.Ordinal) || path.EndsWith("Last", StringComparison.Ordinal))
                {
                    if (before.ValueKind == JsonValueKind.String)
                    {
                        // The stored wall-clock time is kept; only the offset is the zone's.
                        value.GetString()![..19].Should().Be(before.GetString()![..19]);
                        value.GetString().Should().MatchRegex("-0[78]:00$");
                    }
                    else
                    {
                        value.ValueKind.Should().Be(before.ValueKind);
                    }
                }
                else
                {
                    value.GetRawText().Should().Be(before.GetRawText(), $"{url} {path}");
                }
            }
        }

        zoned["/odata/Orders?$select=Id,Stamp"].GetRawText().Should().Contain(
            "\"value\":[{\"Id\":1,\"Stamp\":\"2026-12-11T23:30:00-08:00\"},{\"Id\":2,\"Stamp\":\"2026-11-01T01:30:00.5-08:00\"},{\"Id\":3,\"Stamp\":null}]");
    }

    private static readonly string[] _payloadUrls =
    [
        "/odata/Orders",
        "/odata/Orders?$select=Id,Stamp",
        "/odata/Orders?$select=Name,Total",
        "/odata/Orders(2)",
        "/odata/Customers?$expand=Orders($select=Id,Stamp,Created)",
        "/odata/Customers?$expand=Orders($select=Id,Stamp;$top=1;$count=true)",
        "/odata/Orders?$select=Id&$expand=Customer($expand=Orders($select=Stamp))",
        "/odata/Orders?$apply=aggregate(Stamp with max as Last)",
    ];

    private static async Task<Dictionary<string, JsonElement>> PayloadsAsync(TimeZoneInfo? zone)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddScoped<FakeSession>();
        await using var app = builder.Build();
        var dialect = new CannedDialect(PostgresDialect.Instance, s => s.Select(x => x.Sql.Contains("MAX(", StringComparison.Ordinal)
            ? Table.Of(["a0"], [typeof(DateTime)], [new DateTime(2026, 11, 1, 1, 30, 0)])
            : CannedRows.Answer([x])[0]).ToArray());
        Sources For(FakeSession s) => new(s, dialect);
        var odata = zone is null ? app.MapODataService<FakeSession>("/odata") : app.MapODataService<FakeSession>("/odata", new ODataServiceOptions { DateTimeZone = zone });
        odata.MapEntitySet("Orders", s => For(s).Orders()).MapEntitySet("Lines", s => For(s).Lines())
            .MapEntitySet("Products", s => For(s).Products()).MapEntitySet("Customers", s => For(s).Customers());
        await app.StartAsync();
        using var client = app.GetTestClient();
        var result = new Dictionary<string, JsonElement>();
        foreach (var url in _payloadUrls)
        {
            using var response = await client.GetAsync(new Uri(url, UriKind.Relative));
            response.StatusCode.Should().Be(System.Net.HttpStatusCode.OK, url);
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            result[url] = document.RootElement.Clone();
        }

        await app.StopAsync();
        return result;
    }

    private static List<(string Path, JsonElement Value)> Flatten(JsonElement e, string path = "")
    {
        var list = new List<(string, JsonElement)>();
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var p in e.EnumerateObject())
                {
                    list.AddRange(Flatten(p.Value, path + "/" + p.Name));
                }

                break;
            case JsonValueKind.Array:
                var i = 0;
                foreach (var item in e.EnumerateArray())
                {
                    list.AddRange(Flatten(item, path + "[" + i++.ToString(CultureInfo.InvariantCulture) + "]"));
                }

                break;
            default:
                list.Add((path, e));
                break;
        }

        return list;
    }
}
