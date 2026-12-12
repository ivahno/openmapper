using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using OpenAutoMapper.Sql;
using OpenAutoMapper.Sql.Postgres;
using OpenAutoMapper.Sql.SqlServer;
using Xunit;
using Xunit.Abstractions;

namespace OpenAutoMapper.OData.Parity.Tests;

/// <summary>
/// Queries without HTTP (1.3.2 M3) on both databases: the parity corpus through <see cref="ODataQuery"/> gives the rows,
/// values, order and counts the service gives over HTTP, in every zone; a client mistake is the same error.
/// </summary>
[Collection(ParityGroup.Name)]
public sealed class QueryWithoutHttpTests(ParityFixture db, ITestOutputHelper output)
{
    [ParityFact]
    public async Task The_corpus_reads_the_rows_the_service_writes()
    {
        await using var ours = await ParityHosts.OursAsync(db, ParityTests.Zones);
        using var http = ours.GetTestClient();
        var report = new StringBuilder();
        var failures = new List<string>();
        var compared = 0;
        for (var z = 0; z < ParityTests.Zones.Length; z++)
        {
            var options = new ODataServiceOptions { DateTimeZone = ParityTests.Zones[z] };
            foreach (var provider in new[] { "ms", "pg" })
            {
                await using var sources = await Sources.OpenAsync(db, provider);
                foreach (var url in ParityTests.Corpus)
                {
                    var where = $"[{ParityTests.Zones[z].Id}] [{provider}] {url}";
                    using var response = await http.GetAsync(new Uri($"/ours/{provider}/{z.ToString(CultureInfo.InvariantCulture)}/Rows?{url.Replace(" ", "%20", StringComparison.Ordinal).Replace("+", "%2B", StringComparison.Ordinal)}", UriKind.Relative));
                    using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                    var (status, rows, count, error) = await ReadAsync(url, options, sources.Source);
                    if ((int)response.StatusCode != status)
                    {
                        failures.Add($"{where}: status {status}, over HTTP {(int)response.StatusCode} ({error})");
                        continue;
                    }

                    compared++;
                    if (status != 200)
                    {
                        body.RootElement.GetProperty("error").GetProperty("code").GetString().Should().Be(error, where);
                        continue;
                    }

                    var value = body.RootElement.GetProperty("value").EnumerateArray().ToArray();
                    var diff = Compare(value, rows);
                    if (diff is null && body.RootElement.TryGetProperty("@odata.count", out var c) && c.GetInt64() != count)
                    {
                        diff = $"count {count}, over HTTP {c.GetInt64()}";
                    }

                    report.Append(where).Append(": ").Append(diff ?? $"{rows.Count} rows OK").Append('\n');
                    if (diff is not null)
                    {
                        failures.Add($"{where}: {diff}");
                    }
                }
            }
        }

        report.Append(failures.Count == 0 ? "PASS: " : "FAIL: ").Append(compared.ToString(CultureInfo.InvariantCulture)).Append(" requests compared, ")
            .Append(failures.Count.ToString(CultureInfo.InvariantCulture)).Append(" difference(s)\n");
        output.WriteLine(report.ToString());
        await WriteReportAsync("query-without-http", report.ToString());
        failures.Should().BeEmpty();
    }

    /// <summary>The query through ODataQuery: its status (200 or the error's), the rows by column name, and CountAsync when $count.</summary>
    private static async Task<(int Status, List<Dictionary<string, object?>> Rows, long? Count, string? Error)> ReadAsync(string url, ODataServiceOptions options, SqlSource<ParityRow> source)
    {
        var rows = new List<Dictionary<string, object?>>();
        try
        {
            // The corpus is written unencoded; a URL's query string has '+' as %2B (a raw '+' is a space).
            var query = ODataQuery.Parse<ParityRow>(url.Replace("+", "%2B", StringComparison.Ordinal), options);
            await foreach (var row in query.ReadRowsAsync(source))
            {
                var values = new Dictionary<string, object?>(StringComparer.Ordinal);
                for (var i = 0; i < row.FieldCount; i++)
                {
                    values[row.GetName(i)] = row.GetValue(i);
                }

                rows.Add(values);
            }

            return (200, rows, url.Contains("$count=true", StringComparison.Ordinal) ? await query.CountAsync(source) : null, null);
        }
        catch (ODataException e)
        {
            return (e.Status, rows, null, e.Code);
        }
    }

    /// <summary>
    /// Null when each row holds the payload's values: DateTime as the stored wall-clock time the payload writes (its
    /// offset is the zone's), DateTimeOffset as the same instant, the rest equal.
    /// </summary>
    private static string? Compare(JsonElement[] payload, List<Dictionary<string, object?>> rows)
    {
        if (payload.Length != rows.Count)
        {
            return $"{rows.Count} rows, over HTTP {payload.Length}";
        }

        for (var i = 0; i < rows.Count; i++)
        {
            var members = payload[i].EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal);
            if (!members.SequenceEqual(rows[i].Keys.Order(StringComparer.Ordinal)))
            {
                return $"row {i}: columns {string.Join(",", rows[i].Keys)}, over HTTP {string.Join(",", members)}";
            }

            foreach (var (name, value) in rows[i])
            {
                var json = payload[i].GetProperty(name);
                var same = value switch
                {
                    null => json.ValueKind == JsonValueKind.Null,
                    DateTime dt => json.ValueKind == JsonValueKind.String && DateTimeOffset.Parse(json.GetString()!, CultureInfo.InvariantCulture).DateTime == dt,
                    DateTimeOffset dto => json.ValueKind == JsonValueKind.String && DateTimeOffset.Parse(json.GetString()!, CultureInfo.InvariantCulture) == dto,
                    DateOnly d => json.GetString() == d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    string s => json.GetString() == s,
                    decimal m => json.GetDecimal() == m,
                    int n => json.GetInt32() == n,
                    _ => false,
                };
                if (!same)
                {
                    return $"row {i} {name}: {value}, over HTTP {json.GetRawText()}";
                }
            }
        }

        return null;
    }

    [ParityFact]
    public async Task Two_hundred_thousand_rows_stream_with_bounded_memory()
    {
        const int count = 200_000;
        var report = new StringBuilder();
        foreach (var provider in new[] { "ms", "pg" })
        {
            await using var sources = await Sources.OpenAsync(db, provider);
            var big = await sources.BigAsync(count);
            var query = ODataQuery.Parse<BigRow>("$filter=Id gt 0&$orderby=Stamp desc&$top=10&$count=true");
            var before = GC.GetTotalMemory(forceFullCollection: true);
            long peak = 0, rows = 0, chars = 0;
            await foreach (var row in query.ReadRowsAsync(big, new ODataReadOptions { Paging = ODataPaging.None }))
            {
                chars += row.GetString(1)!.Length;
                if (++rows % 25_000 == 0)
                {
                    peak = Math.Max(peak, GC.GetTotalMemory(forceFullCollection: true) - before);
                }
            }

            rows.Should().Be(count, "Paging.None ignores the grid's $top");
            chars.Should().Be(count * 200L);

            // As JSON into a stream that keeps nothing, measured while it is written (every 4 MiB).
            var counting = new CountingStream(GC.GetTotalMemory(forceFullCollection: true));
            await query.WriteJsonAsync(counting, big, new ODataReadOptions { Paging = ODataPaging.None });
            var jsonRetained = counting.PeakRetained;
            counting.Length.Should().BeGreaterThan(count * 200L);
            counting.Samples.Should().BeGreaterThan(10);

            // Stopping after the first row cancels the command instead of reading the rest.
            var full = System.Diagnostics.Stopwatch.StartNew();
            await foreach (var row in query.ReadRowsAsync(big, new ODataReadOptions { Paging = ODataPaging.None }))
            {
                _ = row.GetInt32(0);
            }

            full.Stop();
            var early = System.Diagnostics.Stopwatch.StartNew();
            await foreach (var row in query.ReadRowsAsync(big, new ODataReadOptions { Paging = ODataPaging.None }))
            {
                break;
            }

            early.Stop();
            (await query.CountAsync(big)).Should().Be(count, "the connection is usable after a cancelled read");

            var line = $"{provider}: {rows:N0} rows read, peak retained growth {peak / 1024.0 / 1024:F2} MiB (a buffered read would hold at least {count * 400L / 1024.0 / 1024:F0} MiB of strings); "
                + $"JSON {counting.Length / 1024.0 / 1024:F1} MiB written, peak retained while writing {jsonRetained / 1024.0 / 1024:F2} MiB ({counting.Samples} samples); "
                + $"full read {full.ElapsedMilliseconds} ms, stopped after the first row in {early.ElapsedMilliseconds} ms";
            report.Append(line).Append('\n');
            output.WriteLine(line);
            peak.Should().BeLessThan(16L * 1024 * 1024, "rows stream from the reader; nothing accumulates");
            jsonRetained.Should().BeLessThan(16L * 1024 * 1024, "the JSON is flushed as it is written");
            early.ElapsedMilliseconds.Should().BeLessThan(Math.Max(250, full.ElapsedMilliseconds / 3), "the rest of the rows aren't read");
        }

        await WriteReportAsync("large-read", report.ToString());
    }

    [ParityFact]
    public async Task Server_paging_reads_the_services_first_page_and_none_reads_every_page()
    {
        var options = new ODataServiceOptions { Limits = new ODataLimits { PageSize = 3 } };
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddScoped(_ => new SqlConnection(db.SqlServer));
        builder.Services.AddScoped(sp => new SqlServerSession(sp.GetRequiredService<SqlConnection>()));
        await using var app = builder.Build();
        app.MapODataService<SqlServerSession>("/paged", options).MapEntitySet("Rows", s => new SqlSource<ParityRow>(s, SqlServerDialect.Instance, ParityHosts.SqlServerRows, []));
        await app.StartAsync();
        using var http = app.GetTestClient();
        await using var sources = await Sources.OpenAsync(db, "ms");
        const string q = "$filter=Id gt 2&$orderby=Stamp desc&$select=Id,Stamp";
        var query = ODataQuery.Parse<ParityRow>(q, options);

        var pages = new List<List<int>>();
        var next = "/paged/Rows?" + q.Replace(" ", "%20", StringComparison.Ordinal);
        while (next is not null)
        {
            using var json = JsonDocument.Parse(await http.GetStringAsync(new Uri(next, UriKind.RelativeOrAbsolute)));
            pages.Add(json.RootElement.GetProperty("value").EnumerateArray().Select(r => r.GetProperty("Id").GetInt32()).ToList());
            next = json.RootElement.TryGetProperty("@odata.nextLink", out var link) ? link.GetString() : null;
        }

        pages.Count.Should().BeGreaterThan(2);
        (await Ids(query, sources.Source, ODataPaging.Server)).Should().Equal(pages[0]);
        (await Ids(query, sources.Source, ODataPaging.None)).Should().Equal(pages.SelectMany(p => p));
        (await Ids(query, sources.Source, ODataPaging.Query)).Should().Equal(pages.SelectMany(p => p), "no $top: no page size");
        await app.StopAsync();

        static async Task<List<int>> Ids(ODataQuery<ParityRow> query, SqlSource<ParityRow> source, ODataPaging paging)
        {
            var ids = new List<int>();
            await foreach (var row in query.ReadRowsAsync(source, new ODataReadOptions { Paging = paging }))
            {
                ids.Add(row.GetInt32(0));
            }

            return ids;
        }
    }

    [ParityFact]
    public async Task Stopping_early_inside_the_callers_transaction_keeps_the_transaction()
    {
        // Cancelling the command would abort a PostgreSQL transaction (25P02) and roll back a SQL Server one with
        // XACT_ABORT ON: inside a transaction the read is left to finish instead.
        foreach (var provider in new[] { "ms", "pg" })
        {
            await using var sources = await Sources.OpenAsync(db, provider);
            var big = await sources.BigAsync(200_000);
            await using var connection = sources.Connection;
            await connection.OpenAsync();
            if (provider == "ms")
            {
                await using var xact = connection.CreateCommand();
                xact.CommandText = "SET XACT_ABORT ON";
                await xact.ExecuteNonQueryAsync();
            }

            var marker = -Random.Shared.Next(1, int.MaxValue);
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                var session = sources.SessionIn(transaction);
                await using (var insert = connection.CreateCommand())
                {
                    insert.Transaction = transaction;
                    insert.CommandText = (provider == "pg" ? "INSERT INTO parity_big VALUES (" : "INSERT INTO dbo.parity_big VALUES (") + marker.ToString(CultureInfo.InvariantCulture)
                        + (provider == "pg" ? ", 'marker', timestamp '2026-01-01')" : ", N'marker', '2026-01-01')");
                    await insert.ExecuteNonQueryAsync();
                }

                await foreach (var row in ODataQuery.Parse<BigRow>("$orderby=Id").ReadRowsAsync(sources.BigIn(big, session), new ODataReadOptions { Paging = ODataPaging.None }))
                {
                    break;
                }

                await transaction.CommitAsync();
            }

            await using var check = connection.CreateCommand();
            check.CommandText = (provider == "pg" ? "DELETE FROM parity_big WHERE id = " : "DELETE FROM dbo.parity_big WHERE id = ") + marker.ToString(CultureInfo.InvariantCulture);
            (await check.ExecuteNonQueryAsync()).Should().Be(1, $"{provider}: the row inserted before the read was committed");
        }
    }

    [ParityFact]
    public async Task A_token_cancelled_after_a_row_stops_the_read_at_the_next_row()
    {
        foreach (var provider in new[] { "ms", "pg" })
        {
            await using var sources = await Sources.OpenAsync(db, provider);
            var big = await sources.BigAsync(200_000);
            using var cts = new CancellationTokenSource();
            var rows = 0;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            {
                await foreach (var row in ODataQuery.Parse<BigRow>("$orderby=Id").ReadRowsAsync(big, new ODataReadOptions { Paging = ODataPaging.None }, cts.Token))
                {
                    rows++;
                    cts.Cancel();
                }
            });
            rows.Should().Be(1, provider);
        }
    }

    [ParityFact]
    public async Task MaxRows_stops_a_read_from_the_database_with_a_413()
    {
        foreach (var provider in new[] { "ms", "pg" })
        {
            await using var sources = await Sources.OpenAsync(db, provider);
            var query = ODataQuery.Parse<ParityRow>("$filter=Id le 10&$orderby=Id");
            var ids = new List<int>();
            var ex = await Assert.ThrowsAsync<ODataException>(async () =>
            {
                await foreach (var row in query.ReadRowsAsync(sources.Source, new ODataReadOptions { Paging = ODataPaging.None, MaxRows = 4 }))
                {
                    ids.Add(row.GetInt32(0));
                }
            });
            ex.Status.Should().Be(413);
            ids.Should().Equal(1, 2, 3, 4);
            (await query.CountAsync(sources.Source)).Should().Be(10);
        }
    }

    private static async Task WriteReportAsync(string name, string text)
    {
        if (Environment.GetEnvironmentVariable("OAM_PARITY_REPORT") is { Length: > 0 } dir)
        {
            Directory.CreateDirectory(dir);
            var tfm = typeof(object).Assembly.GetName().Version!.Major.ToString(CultureInfo.InvariantCulture);
            await File.WriteAllTextAsync(Path.Combine(dir, $"{name}-net{tfm}.md"), text);
        }
    }

    /// <summary>A session on one provider, the parity rows' source, and the large table's.</summary>
    private sealed class Sources : IAsyncDisposable
    {
        private readonly System.Data.Common.DbConnection _connection;
        private readonly ISqlSession _session;
        private readonly bool _postgres;

        private Sources(System.Data.Common.DbConnection connection, ISqlSession session, bool postgres)
        {
            _connection = connection;
            _session = session;
            _postgres = postgres;
        }

        public SqlSource<ParityRow> Source => _postgres
            ? new SqlSource<ParityRow>(_session, PostgresDialect.Instance, ParityHosts.PostgresRows, [])
            : new SqlSource<ParityRow>(_session, SqlServerDialect.Instance, ParityHosts.SqlServerRows, []);

        public System.Data.Common.DbConnection Connection => _connection;

        /// <summary>A session in the caller's transaction on this connection.</summary>
        public ISqlSession SessionIn(System.Data.Common.DbTransaction transaction) => _postgres
            ? new PostgresSession((NpgsqlConnection)_connection, (NpgsqlTransaction)transaction)
            : new SqlServerSession((SqlConnection)_connection, (SqlTransaction)transaction);

        /// <summary>The large table's source on another session.</summary>
        public SqlSource<BigRow> BigIn(SqlSource<BigRow> big, ISqlSession session) => _postgres
            ? new SqlSource<BigRow>(session, PostgresDialect.Instance, big.Description, [])
            : new SqlSource<BigRow>(session, SqlServerDialect.Instance, big.Description, []);

        public static async Task<Sources> OpenAsync(ParityFixture db, string provider)
        {
            if (provider == "pg")
            {
                var connection = new NpgsqlConnection(db.Postgres);
                return new Sources(connection, new PostgresSession(connection), postgres: true);
            }

            var sql = new SqlConnection(db.SqlServer);
            await Task.CompletedTask;
            return new Sources(sql, new SqlServerSession(sql), postgres: false);
        }

        /// <summary>A table of <paramref name="count"/> rows with a 200-character name each, made once per database.</summary>
        public async Task<SqlSource<BigRow>> BigAsync(int count)
        {
            await _connection.OpenAsync();
            await using (var command = _connection.CreateCommand())
            {
                // nosemgrep: csharp-sqli -- the test's own DDL; the only interpolated value is the constant row count
                command.CommandText = _postgres
                    ? $"CREATE TABLE IF NOT EXISTS parity_big (id integer PRIMARY KEY, name character varying(200) NOT NULL, stamp timestamp NOT NULL); "
                        + $"INSERT INTO parity_big SELECT g, repeat('x', 200), timestamp '2026-01-01' + g * interval '1 second' FROM generate_series(1, {count}) g ON CONFLICT DO NOTHING"
                    : $"IF OBJECT_ID(N'dbo.parity_big') IS NULL BEGIN CREATE TABLE dbo.parity_big (id int NOT NULL PRIMARY KEY, name nvarchar(200) NOT NULL, stamp datetime2(7) NOT NULL); "
                        + $"INSERT INTO dbo.parity_big SELECT TOP ({count}) n, REPLICATE(N'x', 200), DATEADD(second, n, '2026-01-01') FROM (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b) AS t END";
                command.CommandTimeout = 300;
                await command.ExecuteNonQueryAsync();
            }

            await _connection.CloseAsync();
            var description = new OpenAutoMapper.Sql.Composition.SqlSourceDescription(
                "Parity.Big",
                new OpenAutoMapper.Sql.Composition.SqlTemplate([_postgres ? "SELECT b.id, b.name, b.stamp FROM parity_big b" : "SELECT b.id, b.name, b.stamp FROM dbo.parity_big b"], []),
                [
                    new("Id", "id", _postgres ? "integer" : "int", false),
                    new("Name", "name", _postgres ? "character varying(200)" : "nvarchar(200)", false),
                    new("Stamp", "stamp", _postgres ? "timestamp without time zone" : "datetime2(7)", false),
                ]);
            return _postgres
                ? new SqlSource<BigRow>(_session, PostgresDialect.Instance, description, [])
                : new SqlSource<BigRow>(_session, SqlServerDialect.Instance, description, []);
        }

        public ValueTask DisposeAsync() => _connection.DisposeAsync();
    }

    /// <summary>Counts what is written and keeps nothing; every 4 MiB, the memory retained since <paramref name="baseline"/>.</summary>
    private sealed class CountingStream(long baseline) : Stream
    {
        private long _length;
        private long _next = 4L * 1024 * 1024;

        public long PeakRetained { get; private set; }

        public int Samples { get; private set; }

        private void Counted(int count)
        {
            _length += count;
            if (_length >= _next)
            {
                _next += 4L * 1024 * 1024;
                Samples++;
                PeakRetained = Math.Max(PeakRetained, GC.GetTotalMemory(forceFullCollection: true) - baseline);
            }
        }

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => _length;

        public override long Position { get => _length; set => throw new NotSupportedException(); }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => Counted(count);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Counted(buffer.Length);
            return default;
        }
    }
}

/// <summary>A wide row for the large read.</summary>
[ODataEntity]
public sealed partial class BigRow
{
    public int Id { get; init; }

    public string Name { get; init; } = "";

    public DateTime Stamp { get; init; }
}
