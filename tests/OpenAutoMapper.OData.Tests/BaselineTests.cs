using System.Data;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenAutoMapper.Sql.Composition;
using OpenAutoMapper.Sql.Postgres;
using OpenAutoMapper.Sql.SqlServer;
using Xunit;

namespace OpenAutoMapper.OData.Tests;

/// <summary>
/// The no-change baseline (1.3.2 plan, R0 and decision C): what 1.3.1 writes for a corpus of requests (the composed SQL
/// and parameters on both dialects, the errors, the JSON payloads over canned rows, and <c>$metadata</c>), kept in
/// <c>Baseline/</c>. A service mapped without the new options must write exactly the same. A difference fails the test;
/// run with <c>OAM_UPDATE_BASELINE=1</c> to rewrite the files only for a deliberate change, which then shows in the diff.
/// </summary>
public sealed class BaselineTests
{
    /// <summary>Requests that exercise every member kind and option, with DateTime and DateTimeOffset members in particular.</summary>
    private static readonly string[] _queries =
    [
        "",
        "$select=Id,Name",
        "$select=*",
        "$select=Id,Stamp,Created,Day,At",
        "$count=true&$top=5&$skip=10",
        "$top=0",
        "$top=0&$count=true",
        "$orderby=Stamp desc,Note,Ratio desc",
        "$orderby=Created,Day desc&$select=Id",
        "$filter=Id eq 1",
        "$filter=Id in (1, 2, 3)",
        "$filter=Name eq 'O''Brien'",
        "$filter=contains(Name,'50%_x') or startswith(Note,'a[b') or endswith(Name,'''')",
        "$filter=not(contains(Name,'x'))",
        "$filter=tolower(Name) eq 'abc' and length(trim(Name)) gt 2 and indexof(Name,'b') ge 0",
        "$filter=substring(Name,1,2) eq 'bc' and concat(Name,'x') ne 'y'",
        "$filter=Total gt 10.5 and Total le 100 and Big ge 9007199254740993",
        "$filter=Ratio lt 1.5e3 and Score ge 2 and Small eq 7",
        "$filter=(Total add 1) mul 2 gt 10 and Big mod 3 eq 1 and Small sub 1 lt 5 and Total div 2 ge 1",
        "$filter=-Total lt 0",
        "$filter=round(Total) eq 3 and floor(Ratio) eq 1 and ceiling(Score) eq 2",
        "$filter=Status eq Test.TStatus'Paid' and Flags has Test.TTags'Gift'",
        "$filter=Status in ('New', 'Paid')",
        "$filter=Note eq null or Active eq true or Active ne false",
        "$filter=Active",
        "$filter=Uid eq 01234567-89ab-cdef-0123-456789abcdef",
        "$filter=Day eq 2026-12-11 and At lt 12:30:00",
        "$filter=Day ge 2026-12-01 and Day lt 2027-01-01",
        "$filter=Created ge 2026-12-11T00:00:00-08:00 and Created lt 2026-12-12T00:00:00-08:00",
        "$filter=Created gt 2026-03-29T01:30:00.1234567+01:00",
        "$filter=Stamp ge 2026-12-11T00:00:00-08:00 and Stamp lt 2026-12-12T00:00:00-08:00",
        "$filter=Stamp eq 2026-03-08T02:30:00Z",
        "$filter=Stamp gt 2026-11-01T01:30:00-07:00 or Stamp le 2026-11-01T01:30:00-08:00",
        "$filter=Stamp in (2026-01-01T00:00:00Z, 2026-06-01T12:00:00+02:00)",
        "$filter=not (Stamp ge 2026-12-11T00:00:00Z and Stamp lt 2026-12-12T00:00:00Z)",
        "$filter=Stamp lt now() and Created lt now()",
        "$filter=Stamp gt Created",
        "$filter=Created le Stamp",
        "$filter=year(Stamp) eq 2026 and month(Stamp) eq 12 and day(Stamp) eq 11",
        "$filter=hour(Stamp) eq 3 and minute(Stamp) eq 4 and second(Stamp) eq 5",
        "$filter=date(Stamp) eq 2026-12-11 and time(Stamp) lt 12:00:00",
        "$filter=year(Created) eq 2026 and hour(Created) eq 8 and date(Created) eq 2026-12-11 and time(Created) gt 01:00:00",
        "$filter=year(Day) eq 2026 and hour(At) eq 1",
        "$filter=Stamp eq @d&@d=2026-12-11T00:00:00-08:00",
        "$filter=Name eq @n&@n='abc'",
        "$filter=Lines/any(l: l/Qty gt 1)",
        "$filter=Lines/all(l: l/Qty gt 1 and l/ProductId eq 100)",
        "$filter=Lines/any()",
        "$expand=Lines",
        "$select=Id&$expand=Lines($filter=Qty gt 1;$orderby=Qty desc;$top=2;$skip=1;$count=true;$select=Id;$expand=Product($select=Name)),Customer($select=Name)&$top=3",
        "$expand=Customer($expand=Orders($select=Id,Stamp;$filter=Stamp lt 2026-12-12T00:00:00-08:00))",
        "$apply=groupby((Status),aggregate(Total with sum as Sum,$count as N))",
        "$apply=filter(Stamp ge 2026-12-11T00:00:00Z)/groupby((Day),aggregate(Stamp with max as Last))",
        "$apply=aggregate(Total with average as Avg,Id with countdistinct as Ids)",
        "$filter=cast(2026-12-11T00:00:00Z,Edm.DateTimeOffset) le Stamp",
        "$filter=Stamp ge cast(2026-12-11T00:00:00-08:00,Edm.DateTimeOffset)",
        "$filter=cast(Stamp,Edm.DateTimeOffset) le 2026-12-11T00:00:00Z",
        "$filter=Stamp ge 2026-12-11",
        "$filter=Stamp eq 'x'",
        "$filter=fractionalseconds(Stamp) eq 0",
        "$filter=Nope eq 1",
        "$expand=Nope",
        "$top=101",
    ];

    /// <summary>Requests of the payload baseline (path and query; a Prefer header after " | ").</summary>
    private static readonly string[] _requests =
    [
        "/odata",
        "/odata/Orders",
        "/odata/Orders?$select=Id,Stamp,Created,Day,At",
        "/odata/Orders?$count=true&$top=2",
        "/odata/Orders?$select=Id,Name&$top=5&$skip=4 | odata.maxpagesize=2",
        "/odata/Orders?$filter=Stamp ge 2026-12-11T00:00:00-08:00&$select=Id,Stamp",
        "/odata/Orders(1)",
        "/odata/Orders(1)?$select=Stamp",
        "/odata/Orders/$count",
        "/odata/Orders?$select=Id&$expand=Lines($select=Id,Qty;$expand=Product),Customer",
        "/odata/Customers?$expand=Orders($select=Id,Stamp,Created)",
        "/odata/Customers?$expand=Orders($select=Id,Stamp;$top=1;$count=true)",
        "/rooted/Orders?$select=Id,Stamp | odata.maxpagesize=1",
        "/odata/Orders?$filter=cast(2026-12-11T00:00:00Z,Edm.DateTimeOffset) le Stamp",
        "/odata/Orders?$filter=Stamp eq 1",
        "/odata/Orders?$top=101",
        "/odata/Orders?$filter=Stamp eq null&$select=Id,Stamp",
        "/odata/Orders?$filter=Stamp ge 2026-12-11T00:00:00-08:00&$select=Id,Stamp | odata.maxpagesize=1",
        "/odata/Orders(1)?$select=Id,Stamp&$expand=Customer",
        "/odata/Customers?$expand=Orders($select=Id,Stamp;$filter=Stamp lt 2026-12-12T00:00:00-08:00)",
        "/odata/Orders?$apply=groupby((Status),aggregate(Total with sum as Sum,$count as N))",
        "/odata/Orders?$apply=aggregate(Stamp with max as Last,Stamp with min as First,Created with max as LastCreated)",
        "/odata/Orders?$apply=filter(Stamp ge 2026-12-11T00:00:00Z)/groupby((Day),aggregate(Stamp with max as Last,Total with average as Avg))",
        "/odata/Orders?$filter=Stamp ge @d and Name ne @n&@d=2026-12-11T00:00:00-08:00&@n='x'&$select=Id,Stamp | odata.maxpagesize=1",
        "/utc-kind/Orders?$select=Id,Stamp",
        "/utc-kind/Orders?$apply=aggregate(Stamp with max as Last)",
        "/local-kind/Orders?$select=Id,Stamp",
        "/local-kind/Orders?$apply=aggregate(Stamp with max as Last)",
        "/local-kind/Customers?$expand=Orders($select=Id,Stamp)",

        // SQL Server's statements: a key lookup, a paged count, a nested expansion.
        "/odata-ms/Orders(1)?$select=Id,Stamp",
        "/odata-ms/Orders?$select=Id,Stamp&$top=2&$skip=1&$count=true",
        "/odata-ms/Customers?$expand=Orders($select=Id,Stamp;$top=1;$count=true)",
    ];

    private static string Dir([CallerFilePath] string path = "") => Path.Combine(Path.GetDirectoryName(path)!, "Baseline");

    private static bool Update => Environment.GetEnvironmentVariable("OAM_UPDATE_BASELINE") == "1";

    /// <summary>
    /// Compares with the committed file, or rewrites it when updating. Only the file's line endings are normalized (a
    /// Windows checkout may have CRLF); the output's are compared as written.
    /// </summary>
    private static void Check(string file, string actual)
    {
        var path = Path.Combine(Dir(), file);
        if (Update)
        {
            Directory.CreateDirectory(Dir());
            File.WriteAllText(path, actual, new UTF8Encoding(false));
            return;
        }

        File.Exists(path).Should().BeTrue($"the baseline {file} is committed (OAM_UPDATE_BASELINE=1 writes it)");
        var expected = File.ReadAllText(path).ReplaceLineEndings("\n");
        if (actual == expected)
        {
            return;
        }

        // The first block that differs, not two whole files.
        var a = actual.Split("\n\n");
        var e = expected.Split("\n\n");
        for (var i = 0; i < Math.Max(a.Length, e.Length); i++)
        {
            var got = i < a.Length ? a[i] : "<missing>";
            var want = i < e.Length ? e[i] : "<missing>";
            got.Should().Be(want, $"block {i} of {file} is part of the 1.3.1 baseline");
        }
    }

    [Fact]
    public void Composed_SQL_and_errors_are_the_baseline()
    {
        var sb = new StringBuilder();
        foreach (var query in _queries)
        {
            sb.Append("## ").Append(query.Length == 0 ? "(no options)" : query).Append('\n');
            foreach (var (name, sources) in new[] { ("pg", Sources.Postgres), ("ms", Sources.SqlServer) })
            {
                sb.Append('[').Append(name).Append("] ");
                try
                {
                    var (sql, ps) = Composer.Sql(sources.All(Composer.Query<TOrder>(query)));
                    sb.Append(sql).Append('\n').Append("-- ").Append(Describe(ps)).Append('\n');
                }
                catch (ODataException ex)
                {
                    sb.Append("error ").Append(ex.Status.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(ex.Code).Append(": ")
                        .Append(ex.Message).Append(ex.Target is null ? "" : " [" + ex.Target + "]").Append('\n');
                }
            }

            sb.Append('\n');
        }

        Check("composed-sql.txt", sb.ToString());
    }

    /// <summary>Each parameter: its value, the value's kind and the store type it is sent as.</summary>
    internal static string Describe(IEnumerable<(string Placeholder, SqlParam Parameter)> ps) =>
        string.Join(", ", ps.Select(p => p.Placeholder + "=" + (p.Parameter.IsBaseParameter
            ? "base"
            : p.Parameter.Value.ToString() + ":" + p.Parameter.Value.Kind + (p.Parameter.StoreType is null ? "" : " " + p.Parameter.StoreType))));

    [Fact]
    public async Task Payloads_and_metadata_are_the_baseline()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        var logs = new List<(LogLevel Level, string Message, Exception? Exception)>();
        builder.Logging.AddProvider(new ListLogger(logs));

        // Debug: the service then describes each statement's parameters (as it logs them), which the baseline records.
        builder.Logging.SetMinimumLevel(LogLevel.Debug);
        builder.Services.AddScoped<FakeSession>();
        await using var app = builder.Build();
        var dialects = new Dictionary<string, CannedDialect>(StringComparer.Ordinal)
        {
            ["/odata"] = new(PostgresDialect.Instance, s => CannedRows.Answer(s)),
            ["/rooted"] = new(PostgresDialect.Instance, s => CannedRows.Answer(s)),

            // DateTime values of other kinds than a reader's Unspecified (Npgsql reads timestamptz as Utc): written the same.
            ["/utc-kind"] = new(PostgresDialect.Instance, s => CannedRows.Answer(s, DataSetDateTime.Utc)),
            ["/local-kind"] = new(PostgresDialect.Instance, s => CannedRows.Answer(s, DataSetDateTime.Local)),

            // "A service mapped without options behaves as one mapped with new ODataServiceOptions()".
            ["/opts"] = new(PostgresDialect.Instance, s => CannedRows.Answer(s)),
            ["/odata-ms"] = new(SqlServerDialect.Instance, s => CannedRows.Answer(s)),
        };
        Map(app.MapODataService<FakeSession>("/odata"), dialects["/odata"]);
        Map(app.MapODataService<FakeSession>("/rooted", serviceRoot: new Uri("https://api.example.com/v1/odata/")), dialects["/rooted"]);
        Map(app.MapODataService<FakeSession>("/utc-kind"), dialects["/utc-kind"]);
        Map(app.MapODataService<FakeSession>("/local-kind"), dialects["/local-kind"]);
        Map(app.MapODataService<FakeSession>("/opts", new ODataServiceOptions()), dialects["/opts"]);
        Map(app.MapODataService<FakeSession>("/odata-ms"), dialects["/odata-ms"]);
        await app.StartAsync();
        using var client = app.GetTestClient();

        var sb = new StringBuilder();
        foreach (var line in _requests)
        {
            var end = line.IndexOfAny(['/', '?', ' '], 1);
            var prefix = end < 0 ? line : line[..end];
            var (status, head, body, sql) = await SendAsync(client, line, dialects[prefix]);
            sb.Append("## ").Append(line).Append('\n').Append(status).Append(' ').Append(head).Append('\n').Append(body).Append('\n').Append(sql).Append('\n');
            if (prefix == "/odata")
            {
                var opts = await SendAsync(client, "/opts" + line["/odata".Length..], dialects["/opts"]);
                (opts.Status, opts.Head, opts.Body.Replace("/opts", "/odata", StringComparison.Ordinal), opts.Sql).Should().Be((status, head, body, sql), line);
            }
        }

        // A 500 here would be the canned rows' fault, not a baseline.
        logs.Where(l => l.Level >= LogLevel.Error).Select(l => l.Message + " " + l.Exception).Should().BeEmpty();
        Check("payloads.txt", sb.ToString());
        var metadata = await client.GetStringAsync(new Uri("/odata/$metadata", UriKind.Relative));
        Check("metadata.xml", metadata);
        (await client.GetStringAsync(new Uri("/opts/$metadata", UriKind.Relative))).Should().Be(metadata);
        await app.StopAsync();
    }

    /// <summary>The response, and the statements and parameters of the round trip the request ran (none for errors before it).</summary>
    private static async Task<(string Status, string Head, string Body, string Sql)> SendAsync(HttpClient client, string line, CannedDialect dialect)
    {
        var before = dialect.Executed.Count;
        var bar = line.IndexOf(" | ", StringComparison.Ordinal);
        var url = (bar < 0 ? line : line[..bar]).Replace(" ", "%20", StringComparison.Ordinal);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(url, UriKind.Relative));
        if (bar >= 0)
        {
            request.Headers.Add("Prefer", line[(bar + 3)..]);
        }

        using var response = await client.SendAsync(request);
        var head = response.Content.Headers.ContentType?.ToString() + " OData-Version: "
            + (response.Headers.TryGetValues("OData-Version", out var v) ? string.Join(",", v) : "-")
            + (response.Headers.TryGetValues("Preference-Applied", out var pa) ? " Preference-Applied: " + string.Join(",", pa) : "");
        var sql = new StringBuilder();
        foreach (var statement in dialect.Executed.Skip(before).SelectMany(x => x))
        {
            sql.Append("-- ").Append(statement.Sql.Replace("\n", " ", StringComparison.Ordinal)).Append('\n')
                .Append("-- ").Append(Describe(statement.Scope.Describe())).Append('\n');
        }

        return (((int)response.StatusCode).ToString(CultureInfo.InvariantCulture), head, await response.Content.ReadAsStringAsync(), sql.ToString());
    }

    [Fact]
    public void The_host_time_zone_CI_asks_for_is_the_one_the_process_has()
    {
        // CI runs the baseline again under TZ=America/Los_Angeles; it would pass silently if the setting didn't take.
        if (Environment.GetEnvironmentVariable("TZ") is { Length: > 0 } tz && !OperatingSystem.IsWindows())
        {
            TimeZoneInfo.Local.HasSameRules(TimeZoneInfo.FindSystemTimeZoneById(tz)).Should().BeTrue($"TZ={tz}");
        }
    }

    [Theory]
    [InlineData(DataSetDateTime.UnspecifiedLocal, DateTimeKind.Unspecified)]
    [InlineData(DataSetDateTime.Utc, DateTimeKind.Utc)]
    [InlineData(DataSetDateTime.Local, DateTimeKind.Local)]
    public void The_canned_rows_return_DateTime_values_of_the_kind_asked_for(DataSetDateTime mode, DateTimeKind kind)
    {
        var (sql, _) = Composer.Sql(Sources.Postgres.All(Composer.Query<TOrder>("$select=Id,Stamp")));
        using var reader = new DataTableReader(CannedRows.Answer([new ComposedStatement(sql, Sources.Postgres.Dialect.CreateBatchScope())], mode));
        reader.Read().Should().BeTrue();
        var stamp = reader.GetDateTime(1);
        (stamp, stamp.Kind).Should().Be((new DateTime(2026, 12, 11, 23, 30, 0, kind), kind));
    }

    private static void Map(ODataServiceBuilder<FakeSession> odata, CannedDialect dialect)
    {
        Sources For(FakeSession s) => new(s, dialect);
        odata.MapEntitySet("Orders", s => For(s).Orders())
            .MapEntitySet("Lines", s => For(s).Lines())
            .MapEntitySet("Products", s => For(s).Products())
            .MapEntitySet("Customers", s => For(s).Customers());
    }
}

/// <summary>
/// A tiny database for canned result sets: the rows of each test table, answered with the columns each composed
/// statement selects (its outer SELECT list), in that order. Filters aren't applied: the baseline records how rows are
/// written, not which rows a filter keeps.
/// </summary>
internal static partial class CannedRows
{
    private static readonly Dictionary<string, Type> _types = new(StringComparer.Ordinal)
    {
        ["id"] = typeof(int),
        ["name"] = typeof(string),
        ["total"] = typeof(decimal),
        ["status"] = typeof(int),
        ["flags"] = typeof(short),
        ["note"] = typeof(string),
        ["created_at"] = typeof(DateTimeOffset),
        ["day"] = typeof(DateOnly),
        ["at_time"] = typeof(TimeOnly),
        ["ratio"] = typeof(double),
        ["score"] = typeof(float),
        ["uid"] = typeof(Guid),
        ["active"] = typeof(bool),
        ["stamp"] = typeof(DateTime),
        ["small"] = typeof(byte),
        ["big"] = typeof(long),
        ["customer_id"] = typeof(int),
        ["order_id"] = typeof(int),
        ["qty"] = typeof(int),
        ["product_id"] = typeof(long),
        ["oa_rn"] = typeof(long),
        ["oa_cnt"] = typeof(long),
    };

    /// <summary>
    /// Three orders: a DateTime in winter, one in the hour PostgreSQL and SQL Server see twice in an autumn DST change in
    /// America/Los_Angeles, and null; DateTimeOffsets with three offsets; every other kind once with a value and once null.
    /// </summary>
    private static readonly Dictionary<string, object?>[] _orders =
    [
        Row(("id", 1), ("name", "Ann \"A\" <b>"), ("total", 12.50m), ("status", 1), ("flags", (short)3), ("note", null),
            ("created_at", new DateTimeOffset(2026, 12, 11, 8, 0, 0, TimeSpan.FromHours(-8))), ("day", new DateOnly(2026, 12, 11)),
            ("at_time", new TimeOnly(1, 2, 3, 400)), ("ratio", 0.5), ("score", 1.25f), ("uid", new Guid("01234567-89ab-cdef-0123-456789abcdef")),
            ("active", true), ("stamp", new DateTime(2026, 12, 11, 23, 30, 0, DateTimeKind.Unspecified)), ("small", (byte)7),
            ("big", 9007199254740993L), ("customer_id", 5)),
        Row(("id", 2), ("name", "Bob"), ("total", -0.01m), ("status", 2), ("flags", (short)0), ("note", "n"),
            ("created_at", new DateTimeOffset(2026, 3, 29, 1, 30, 0, 123, TimeSpan.FromHours(1))), ("day", null),
            ("at_time", null), ("ratio", double.NaN), ("score", float.PositiveInfinity), ("uid", Guid.Empty),
            ("active", null), ("stamp", new DateTime(2026, 11, 1, 1, 30, 0, 500, DateTimeKind.Unspecified)), ("small", (byte)0),
            ("big", -1L), ("customer_id", 5)),
        Row(("id", 3), ("name", ""), ("total", 0m), ("status", 99), ("flags", (short)16), ("note", "\u00e9\u2028"),
            ("created_at", new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.FromMinutes(330))), ("day", new DateOnly(1, 1, 1)),
            ("at_time", new TimeOnly(23, 59, 59, 999)), ("ratio", null), ("score", null), ("uid", Guid.Empty),
            ("active", false), ("stamp", null), ("small", (byte)255), ("big", long.MaxValue), ("customer_id", null)),
    ];

    private static readonly Dictionary<string, object?>[] _lines =
    [
        Row(("id", 11), ("order_id", 1), ("qty", 2), ("product_id", 100L)),
        Row(("id", 12), ("order_id", 1), ("qty", 1), ("product_id", 101L)),
        Row(("id", 21), ("order_id", 2), ("qty", 5), ("product_id", 100L)),
    ];

    private static readonly Dictionary<string, object?>[] _products =
    [
        Row(("id", 100L), ("name", "Widget")),
        Row(("id", 101L), ("name", "Gadget \\ \"q\"")),
    ];

    private static readonly Dictionary<string, object?>[] _customers =
    [
        Row(("id", 5), ("name", "Acme")),
        Row(("id", 9), ("name", "Zed")),
    ];

    private static Dictionary<string, object?> Row(params (string Column, object? Value)[] values) =>
        values.ToDictionary(v => v.Column, v => v.Value, StringComparer.Ordinal);

    /// <summary>
    /// The result sets of a round trip. <paramref name="dateTimeMode"/> sets the Kind the reader returns DateTime values
    /// with: Unspecified by default, as SqlClient and Npgsql return datetime2 and timestamp; Utc as Npgsql returns
    /// timestamptz read as DateTime.
    /// </summary>
    public static DataTable[] Answer(IReadOnlyList<ComposedStatement> statements, DataSetDateTime dateTimeMode = DataSetDateTime.UnspecifiedLocal) =>
        statements.Select(s => Answer(s.Sql, dateTimeMode)).ToArray();

    private static DataTable Answer(string sql, DataSetDateTime dateTimeMode)
    {
        var items = SelectList(sql);
        var columns = items.Select(i => i.Name).ToArray();
        var table = TableOf(sql);
        if (columns is ["count"])
        {
            return Table.Count(table.Length);
        }

        if (columns.All(c => ApplyColumn().IsMatch(c)))
        {
            return Aggregated(items.Select(i => (i.Name, Definition(sql, i.Name))).ToArray(), table, dateTimeMode);
        }

        // Children are numbered per parent (oa_rn) and counted (oa_cnt) by the column they are partitioned on.
        var partition = columns.Contains("oa_rn") && PartitionBy().Match(sql) is { Success: true } m ? m.Groups[1].Value : null;
        var rows = partition is null ? table : table.OrderBy(r => r[partition] as int? ?? int.MaxValue).ThenBy(r => r["id"]).ToArray();
        var t = new DataTable();
        foreach (var c in columns)
        {
            // The type a row holds (products' ids are bigint), else the column's usual one.
            var held = table.Select(r => r.TryGetValue(c, out var v) ? v : null).FirstOrDefault(v => v is not null)?.GetType();
            Add(t, c, held ?? (_types.TryGetValue(c, out var type) ? type : typeof(string)), dateTimeMode);
        }

        var numbers = new Dictionary<object, long>();
        foreach (var r in rows)
        {
            var key = partition is null ? 0 : r[partition] ?? DBNull.Value;
            numbers[key] = numbers.GetValueOrDefault(key) + 1;
            t.Rows.Add(columns.Select(c => c switch
            {
                "oa_rn" => numbers[key],
                "oa_cnt" => rows.LongCount(x => Equals(x[partition!] ?? DBNull.Value, key)),
                _ => (r.TryGetValue(c, out var v) ? v : null) ?? DBNull.Value,
            }).ToArray());
        }

        return t;
    }

    /// <summary>The expression an inner SELECT names <paramref name="alias"/> (<c>SUM(b."total") AS "a0"</c>).</summary>
    private static string Definition(string sql, string alias)
    {
        var at = sql.IndexOf(" AS \"" + alias + "\"", StringComparison.Ordinal);
        if (at < 0)
        {
            at = sql.IndexOf(" AS [" + alias + "]", StringComparison.Ordinal);
        }

        var depth = 0;
        var start = at;
        while (start > 0)
        {
            var ch = sql[start - 1];
            depth += ch == ')' ? 1 : ch == '(' ? -1 : 0;
            if (depth < 0 || (depth == 0 && (ch == ',' || sql.AsSpan(0, start).EndsWith("SELECT ", StringComparison.Ordinal))))
            {
                break;
            }

            start--;
        }

        return sql[start..at].Trim();
    }

    private static void Add(DataTable t, string name, Type type, DataSetDateTime dateTimeMode)
    {
        var column = t.Columns.Add(name, type);
        if (type == typeof(DateTime))
        {
            column.DateTimeMode = dateTimeMode;
        }
    }

    /// <summary>
    /// $apply output (g0… group keys, a0… aggregates), one row: a key or MIN/MAX/SUM/AVG takes the type and the first
    /// row's value of the column it reads; a count is the number of rows; a CAST to float is a double, to bigint a long.
    /// </summary>
    private static DataTable Aggregated((string Name, string Text)[] items, Dictionary<string, object?>[] table, DataSetDateTime dateTimeMode)
    {
        var t = new DataTable();
        var row = new object[items.Length];
        for (var i = 0; i < items.Length; i++)
        {
            var text = items[i].Text;
            var column = ColumnRef().Match(text) is { Success: true } c ? c.Groups[1].Value : null;
            (Type Type, object Value) cell = text.StartsWith("COUNT", StringComparison.Ordinal) ? (typeof(long), (long)table.Length)
                : text.Contains("AS float", StringComparison.Ordinal) || text.Contains("double precision", StringComparison.Ordinal) ? (typeof(double), 1.5)
                : text.Contains("AS bigint", StringComparison.Ordinal) ? (typeof(long), 6L)
                : column is not null && table[0].TryGetValue(column, out var v) && v is not null ? (v.GetType(), v)
                : throw new InvalidOperationException("No canned value for " + text);
            Add(t, items[i].Name, cell.Type, dateTimeMode);
            row[i] = cell.Value;
        }

        t.Rows.Add(row);
        return t;
    }

    /// <summary>The rows of the first base query the statement reads (its own source; parents appear later in the text).</summary>
    private static Dictionary<string, object?>[] TableOf(string sql) => BaseTable().Match(sql).Groups[1].Value switch
    {
        "orders" => _orders,
        "lines" => _lines,
        "products" => _products,
        "customers" => _customers,
        var other => throw new InvalidOperationException("No canned table " + other + " in " + sql),
    };

    /// <summary>The outer SELECT list: each item's name (an alias, else the column a qualified reference names) and text.</summary>
    private static (string Name, string Text)[] SelectList(string sql)
    {
        var depth = 0;
        var end = -1;
        for (var i = 7; i < sql.Length && end < 0; i++)
        {
            depth += sql[i] == '(' ? 1 : sql[i] == ')' ? -1 : 0;
            if (depth == 0 && string.CompareOrdinal(sql, i, " FROM ", 0, 6) == 0)
            {
                end = i;
            }
        }

        var items = new List<(string, string)>();
        var start = 7;
        depth = 0;
        for (var i = 7; i <= end; i++)
        {
            if (i == end || (sql[i] == ',' && depth == 0))
            {
                var item = sql[start..i].Trim();
                items.Add((item.StartsWith("COUNT", StringComparison.Ordinal) && !item.Contains(" AS ", StringComparison.Ordinal)
                    ? "count"
                    : LastName().Matches(item)[^1].Groups[1].Value, item));
                start = i + 1;
            }
            else
            {
                depth += sql[i] == '(' ? 1 : sql[i] == ')' ? -1 : 0;
            }
        }

        return [.. items];
    }

    [GeneratedRegex("""["\[]([A-Za-z_0-9]+)["\]]""")]
    private static partial Regex LastName();

    [GeneratedRegex("""FROM (?:dbo\.)?(orders|lines|products|customers) """)]
    private static partial Regex BaseTable();

    [GeneratedRegex("""PARTITION BY [a-z0-9]+\.["\[]([a-z_]+)["\]]""")]
    private static partial Regex PartitionBy();

    [GeneratedRegex("""^[ga][0-9]+$""")]
    private static partial Regex ApplyColumn();

    [GeneratedRegex("""[a-z0-9]+\.["\[]([a-z_]+)["\]]""")]
    private static partial Regex ColumnRef();
}
