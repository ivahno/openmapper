using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Xunit;
using Xunit.Abstractions;

namespace OpenAutoMapper.OData.Parity.Tests;

/// <summary>
/// The 1.3.2 parity suite (plan §4): every URL of the corpus against Microsoft.AspNetCore.OData and against
/// MapODataService on SQL Server and PostgreSQL, in UTC, America/Los_Angeles, Europe/Berlin and Asia/Kolkata (a half-hour
/// offset), over rows at the DST edges. The responses must agree: the same status; for a 200 the same rows in the same
/// order, <c>@odata.count</c>, and each value: DateTime members (Stamp, Maybe) as the same instant at the same offset,
/// DateTimeOffset members as the same instant (and offset, except on PostgreSQL, whose timestamptz keeps none), other
/// values equal. With <c>OAM_PARITY_REPORT</c> set to a directory, each zone's comparison is written there. Not in the
/// corpus, because the stacks differ on purpose: <c>ne</c> on a nullable member (OData's null rules, ADR 0004 D7, keep
/// <c>null ne 3</c>; Microsoft's in-memory null propagation drops it), literals finer than PostgreSQL's microseconds, and
/// the cases <see cref="KnownDifferenceTests"/> pins.
/// </summary>
[Collection(ParityGroup.Name)]
public sealed class ParityTests(ParityFixture db, ITestOutputHelper output)
{
    public static readonly TimeZoneInfo[] Zones =
    [
        TimeZoneInfo.Utc,
        TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles"),
        TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin"),
        TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata"),
    ];

    /// <summary>The corpus URLs both stacks must refuse (400); every other one must be a 200 on Microsoft's stack.</summary>
    public static readonly string[] Refused =
    [
        "$filter=Stamp ge cast(2026-12-11,Edm.DateTimeOffset)&$select=Id",
        "$filter=Stamp ge cast(2026-12-11T00:00:00Z,Edm.Int32)&$select=Id",
    ];

    /// <summary>What the stacks are asked, in every zone.</summary>
    public static readonly string[] Corpus =
    [
        "$select=Id,Stamp,Maybe,Created,Day",
        "$select=Name,Amount,Qty",

        // Day ranges as grid clients write them, at several offsets, and their negation.
        "$filter=Stamp ge 2026-12-11T00:00:00-08:00 and Stamp lt 2026-12-12T00:00:00-08:00&$select=Id",
        "$filter=Stamp ge 2026-12-11T00:00:00Z and Stamp lt 2026-12-12T00:00:00Z&$select=Id",
        "$filter=Stamp ge 2026-12-11T00:00:00+01:00 and Stamp lt 2026-12-12T00:00:00+01:00&$select=Id",
        "$filter=Stamp ge 2026-12-11T00:00:00+05:30 and Stamp lt 2026-12-12T00:00:00+05:30&$select=Id",
        "$filter=not(Stamp ge 2026-12-11T00:00:00-08:00 and Stamp lt 2026-12-12T00:00:00-08:00)&$select=Id",
        "$filter=(Stamp ge 2026-12-11T00:00:00-08:00) and (Stamp lt 2026-12-12T00:00:00-08:00)&$select=Id",
        "$filter=Stamp lt 2026-12-11T00:00:00-08:00&$select=Id",
        "$filter=Stamp ge 2026-12-11T00:00:00-08:00&$select=Id",
        "$filter=Maybe ge 2026-12-11T00:00:00-08:00&$select=Id",
        "$filter=Maybe lt 2026-12-12T00:00:00.001Z&$select=Id",
        "$filter=Maybe eq null&$select=Id",
        "$filter=Maybe ne null and Maybe le 2026-11-01T10:00:00Z&$select=Id",

        // Instants that map to the DST edges' wall-clock times.
        "$filter=Stamp eq 2026-11-01T08:30:00Z&$select=Id",
        "$filter=Stamp eq 2026-11-01T09:30:00Z&$select=Id",
        "$filter=Stamp eq 2026-03-08T10:30:00Z&$select=Id",
        "$filter=Stamp eq 2026-03-08T09:59:59Z&$select=Id",
        "$filter=Stamp eq 2026-03-29T01:30:00Z&$select=Id",
        "$filter=Stamp eq 2026-10-25T00:30:00Z&$select=Id",
        "$filter=Stamp eq 2026-10-25T01:30:00Z&$select=Id",
        "$filter=Stamp gt 2026-11-01T08:00:00Z and Stamp le 2026-11-01T10:00:00Z&$select=Id",
        "$filter=Stamp ge 2026-03-08T09:00:00Z and Stamp lt 2026-03-08T11:00:00Z&$select=Id",
        "$filter=Stamp eq 2026-12-31T23:59:59-08:00 or Stamp eq 2027-01-01T07:59:59Z&$select=Id",

        // Date parts of a DateTime member are those of the stored value.
        "$filter=year(Stamp) eq 2026 and month(Stamp) eq 12 and day(Stamp) eq 11&$select=Id",
        "$filter=hour(Stamp) eq 2 and minute(Stamp) eq 30&$select=Id",
        "$filter=second(Stamp) eq 59&$select=Id",
        "$filter=date(Stamp) eq 2026-12-11&$select=Id",
        "$filter=time(Stamp) lt 12:00:00&$select=Id",
        "$filter=year(Maybe) eq 2027 or hour(Maybe) eq 0&$select=Id",

        // now() against the zone's wall clock (rows 13 and 14 are three hours before and after UTC's).
        "$filter=Stamp lt now()&$select=Id",
        "$filter=Stamp gt now()&$select=Id",
        "$filter=Maybe lt now()&$select=Id",
        "$filter=Created lt now()&$select=Id",

        // DateTimeOffset members are unchanged by the zone.
        "$filter=Created ge 2026-12-11T00:00:00-08:00 and Created lt 2026-12-12T00:00:00-08:00&$select=Id",
        "$filter=Created eq 2026-12-11T16:00:00Z&$select=Id,Created",

        // Ordering, paging, counting, selection.
        "$orderby=Stamp desc&$select=Id",
        "$orderby=Maybe,Id desc&$select=Id",
        "$orderby=Maybe desc&$select=Id,Maybe",
        "$count=true&$top=3&$skip=2&$orderby=Stamp&$select=Id,Stamp",
        "$top=2&$skip=12&$select=Id",
        "$count=true&$filter=Stamp ge 2026-12-11T00:00:00-08:00&$top=1&$select=Id",

        // Literal casts as grid clients write every date filter (1.3.2 M2), with the identity and widening casts.
        "$filter=(Stamp ge cast(2026-12-11T00:00:00-08:00,Edm.DateTimeOffset)) and (Stamp lt cast(2026-12-12T00:00:00-08:00,Edm.DateTimeOffset))&$select=Id",
        "$filter=not((Stamp ge cast(2026-12-11T00:00:00-08:00,Edm.DateTimeOffset)) and (Stamp lt cast(2026-12-12T00:00:00-08:00,Edm.DateTimeOffset)))&$select=Id",
        "$filter=Stamp lt cast(2026-12-11T00:00:00-08:00,Edm.DateTimeOffset)&$select=Id",
        "$filter=Stamp ge cast(2026-12-11T00:00:00+05:30, 'Edm.DateTimeOffset')&$select=Id",
        "$filter=Maybe ge cast(2026-12-11T00:00:00+01:00,Edm.DateTimeOffset) or Maybe eq null&$select=Id",
        "$filter=Maybe eq cast(null,Edm.DateTimeOffset)&$select=Id",
        "$filter=Created ge cast(2026-12-11T00:00:00-08:00,Edm.DateTimeOffset)&$select=Id",
        "$filter=Stamp ge cast(cast(2026-11-01T09:30:00Z,Edm.DateTimeOffset),Edm.DateTimeOffset)&$select=Id",
        "$filter=Qty eq cast(3,Edm.Int64) or Amount eq cast(2,Edm.Decimal) or Qty eq cast(5,Edm.Int32)&$select=Id",
        "$filter=Name eq cast('o''brien',Edm.String)&$select=Id",
        "$filter=Day eq cast(2026-12-11,Edm.Date)&$select=Id",
        "$filter=Stamp ge cast(2026-12-11,Edm.DateTimeOffset)&$select=Id",
        "$filter=Stamp ge cast(2026-12-11T00:00:00Z,Edm.Int32)&$select=Id",

        // Strings and numbers as grid clients filter them.
        "$filter=contains(Name,'''')&$select=Id",
        "$filter=contains(Name,'%')&$select=Id",
        "$filter=startswith(Name,'50%')&$select=Id",
        "$filter=endswith(Name,'[x]')&$select=Id",
        "$filter=contains(Name,'_')&$select=Id",
        "$filter=Name eq 'o''brien'&$select=Id",
        "$filter=Qty eq null or Qty gt 5&$select=Id",
        "$filter=Amount ge 2.5 and Amount lt 10&$select=Id,Amount",
        "$filter=Day ge 2026-12-11&$select=Id,Day",
        "$filter=(Stamp ge 2026-12-01T00:00:00-08:00 and Stamp lt 2027-01-01T00:00:00-08:00) and (Maybe ge 2026-12-01T00:00:00-08:00 or Maybe eq null) and Amount ne 3 and Amount gt 1 and not contains(Name,'x') and Day le 2026-12-31&$orderby=Maybe desc,Stamp&$select=Id,Name",
    ];

    [ParityFact]
    public async Task UTC() => await CompareAsync(0);

    [ParityFact]
    public async Task America_Los_Angeles() => await CompareAsync(1);

    [ParityFact]
    public async Task Europe_Berlin() => await CompareAsync(2);

    [ParityFact]
    public async Task Asia_Kolkata() => await CompareAsync(3);

    private async Task CompareAsync(int zoneIndex)
    {
        var zone = Zones[zoneIndex];
        await using var microsoft = await ParityHosts.MicrosoftAsync(db.Rows, zone);
        await using var ours = await ParityHosts.OursAsync(db, Zones);
        using var ms = microsoft.GetTestClient();
        using var us = ours.GetTestClient();
        var report = new StringBuilder().Append("# Parity in ").Append(zone.Id).Append(" (rows: ").Append(db.Rows.Count.ToString(CultureInfo.InvariantCulture)).Append(")\n\n");
        var failures = new List<string>();
        foreach (var url in Corpus)
        {
            var reference = await GetAsync(ms, "/odata/Rows?" + url);

            // A URL both stacks refuse by mistake (an unencoded '+', a typo) would agree and test nothing.
            if ((reference.Status == HttpStatusCode.OK) == Refused.Contains(url))
            {
                failures.Add($"[{zone.Id}] {url}: Microsoft answered {(int)reference.Status}, the corpus expects {(Refused.Contains(url) ? "a 400" : "a 200")}");
            }
            report.Append("## ").Append(url).Append('\n').Append("microsoft: ").Append(reference.Summary).Append('\n');
            foreach (var provider in new[] { "ms", "pg" })
            {
                var actual = await GetAsync(us, $"/ours/{provider}/{zoneIndex.ToString(CultureInfo.InvariantCulture)}/Rows?{url}");
                var diff = Compare(reference, actual, provider == "pg");
                report.Append(provider == "ms" ? "sqlserver: " : "postgres:  ").Append(actual.Summary).Append(diff is null ? "  OK" : "  DIFFERS: " + diff).Append('\n');
                if (diff is not null)
                {
                    failures.Add($"[{zone.Id}] [{provider}] {url}: {diff}");
                }
            }

            report.Append('\n');
        }

        report.Append(failures.Count == 0 ? "PASS: " : "FAIL: ").Append(Corpus.Length.ToString(CultureInfo.InvariantCulture)).Append(" URLs x 2 providers, ")
            .Append(failures.Count.ToString(CultureInfo.InvariantCulture)).Append(" difference(s)\n");
        output.WriteLine(report.ToString());
        if (Environment.GetEnvironmentVariable("OAM_PARITY_REPORT") is { Length: > 0 } dir)
        {
            Directory.CreateDirectory(dir);
            var tfm = typeof(object).Assembly.GetName().Version!.Major.ToString(CultureInfo.InvariantCulture);
            await File.WriteAllTextAsync(Path.Combine(dir, $"parity-{zoneIndex}-{zone.Id.Replace('/', '_')}-net{tfm}.md"), report.ToString());
        }

        failures.Should().BeEmpty();
    }

    private sealed record Response(HttpStatusCode Status, JsonElement? Json, string Raw)
    {
        public string Summary => Json is { } j && j.TryGetProperty("value", out var v)
            ? $"{(int)Status} ids [{string.Join(",", v.EnumerateArray().Select(r => r.TryGetProperty("Id", out var id) ? id.GetRawText() : "?"))}]"
                + (j.TryGetProperty("@odata.count", out var c) ? " count " + c.GetRawText() : "")
            : $"{(int)Status} {Raw[..Math.Min(Raw.Length, 160)]}";
    }

    private static async Task<Response> GetAsync(HttpClient client, string url)
    {
        using var response = await client.GetAsync(new Uri(url.Replace(" ", "%20", StringComparison.Ordinal).Replace("+", "%2B", StringComparison.Ordinal), UriKind.Relative));
        var raw = await response.Content.ReadAsStringAsync();
        JsonElement? json = null;
        if ((response.Content.Headers.ContentType?.MediaType ?? "").Contains("json", StringComparison.Ordinal))
        {
            using var doc = JsonDocument.Parse(raw);
            json = doc.RootElement.Clone();
        }

        return new Response(response.StatusCode, json, raw);
    }

    /// <summary>Null when the responses agree, else what differs.</summary>
    private static string? Compare(Response reference, Response actual, bool postgres)
    {
        if (reference.Status != actual.Status)
        {
            return $"status {(int)actual.Status}, Microsoft {(int)reference.Status}";
        }

        if (reference.Status != HttpStatusCode.OK)
        {
            return null;
        }

        var r = reference.Json!.Value;
        var a = actual.Json!.Value;
        var rc = r.TryGetProperty("@odata.count", out var x) ? x.GetInt64() : (long?)null;
        var ac = a.TryGetProperty("@odata.count", out var y) ? y.GetInt64() : (long?)null;
        if (rc != ac)
        {
            return $"@odata.count {ac}, Microsoft {rc}";
        }

        var rows = r.GetProperty("value").EnumerateArray().ToArray();
        var ours = a.GetProperty("value").EnumerateArray().ToArray();
        if (rows.Length != ours.Length)
        {
            return $"{ours.Length} rows, Microsoft {rows.Length}";
        }

        for (var i = 0; i < rows.Length; i++)
        {
            var expected = rows[i].EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
            var got = ours[i].EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
            if (!expected.Keys.Order(StringComparer.Ordinal).SequenceEqual(got.Keys.Order(StringComparer.Ordinal)))
            {
                return $"row {i}: members {string.Join(",", got.Keys)}, Microsoft {string.Join(",", expected.Keys)}";
            }

            foreach (var (name, value) in expected)
            {
                if (!Same(name, value, got[name], postgres))
                {
                    return $"row {i} ({(got.TryGetValue("Id", out var id) ? "Id " + id.GetRawText() : "")}) {name}: {got[name].GetRawText()}, Microsoft {value.GetRawText()}";
                }
            }
        }

        return null;
    }

    private static bool Same(string member, JsonElement expected, JsonElement actual, bool postgres)
    {
        if (expected.ValueKind != actual.ValueKind)
        {
            return false;
        }

        switch (expected.ValueKind)
        {
            case JsonValueKind.Number:
                return expected.GetDecimal() == actual.GetDecimal();
            case JsonValueKind.String when member is "Stamp" or "Maybe" or "Created":
                var e = DateTimeOffset.Parse(expected.GetString()!, CultureInfo.InvariantCulture);
                var g = DateTimeOffset.Parse(actual.GetString()!, CultureInfo.InvariantCulture);
                return e.UtcDateTime == g.UtcDateTime && (e.Offset == g.Offset || (postgres && member == "Created"));
            case JsonValueKind.String:
                // The same text; the writers escape differently (Utf8JsonWriter writes ' as \u0027).
                return expected.GetString() == actual.GetString();
            default:
                return expected.GetRawText() == actual.GetRawText();
        }
    }
}
