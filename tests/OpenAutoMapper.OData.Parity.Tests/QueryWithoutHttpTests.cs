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

            // Stopping after the first row cancels the command instead of reading the rest. Measured on ten times the rows
            // (streamed in key order, no sort), so draining the rest would take about ten full reads of the table, while
            // a cancellation costs about the same whatever is left (on a fast local PostgreSQL a cancel costs about as
            // much as reading 200,000 rows, so the table alone can't tell them apart).
            var byKey = ODataQuery.Parse<BigRow>("$orderby=Id");
            var full = System.Diagnostics.Stopwatch.StartNew();
            await foreach (var row in byKey.ReadRowsAsync(big, new ODataReadOptions { Paging = ODataPaging.None }))
            {
                _ = row.GetInt32(0);
            }

            full.Stop();
            var tenfold = sources.Tenfold(big);
            var early = System.Diagnostics.Stopwatch.StartNew();
            await foreach (var row in byKey.ReadRowsAsync(tenfold, new ODataReadOptions { Paging = ODataPaging.None }))
            {
                break;
            }

            early.Stop();
            (await query.CountAsync(big)).Should().Be(count, "the connection is usable after a cancelled read");

            var line = $"{provider}: {rows:N0} rows read, peak retained growth {peak / 1024.0 / 1024:F2} MiB (a buffered read would hold at least {count * 400L / 1024.0 / 1024:F0} MiB of strings); "
                + $"JSON {counting.Length / 1024.0 / 1024:F1} MiB written, peak retained while writing {jsonRetained / 1024.0 / 1024:F2} MiB ({counting.Samples} samples); "
                + $"full read {full.ElapsedMilliseconds} ms, stopped after the first of {count * 10:N0} rows in {early.ElapsedMilliseconds} ms";
            report.Append(line).Append('\n');
            output.WriteLine(line);
            peak.Should().BeLessThan(16L * 1024 * 1024, "rows stream from the reader; nothing accumulates");
            jsonRetained.Should().BeLessThan(16L * 1024 * 1024, "the JSON is flushed as it is written");
            early.ElapsedMilliseconds.Should().BeLessThan(Math.Max(250, full.ElapsedMilliseconds * 2), "the rest of the rows aren't read");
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
    public async Task No_way_of_stopping_a_read_loses_a_transaction_the_read_cant_see_or_doesnt_own()
    {
        // A cancelled statement aborts a PostgreSQL transaction (the commit then saves nothing) and rolls back a SQL Server
        // one with XACT_ABORT ON. On a connection that was already open, or under an ambient transaction, nothing cancels
        // a running statement: the token is checked between rows and the rest is read and dropped.
        var byStamp = ODataQuery.Parse<BigRow>("$orderby=Stamp desc");
        foreach (var provider in new[] { "ms", "pg" })
        {
            await using var sources = await Sources.OpenAsync(db, provider);
            var big = await sources.BigAsync(200_000);
            var connection = sources.Connection;

            // The session's transaction, and a token cancelled after the first row: SqlClient, handed a cancelled token,
            // would cancel the command itself.
            await InTransactionAsync(provider, connection, async (transaction, marker) =>
            {
                using var cts = new CancellationTokenSource();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                {
                    await foreach (var row in byStamp.ReadRowsAsync(sources.BigIn(big, sources.SessionIn(transaction!)), new ODataReadOptions { Paging = ODataPaging.None }, cts.Token))
                    {
                        cts.Cancel();
                    }
                });
            });

            // The session's transaction, and a token that fires while the sort runs: the statement isn't interrupted.
            await InTransactionAsync(provider, connection, async (transaction, marker) =>
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(15));
                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                {
                    await foreach (var row in byStamp.ReadRowsAsync(sources.BigIn(big, sources.SessionIn(transaction!)), new ODataReadOptions { Paging = ODataPaging.None }, cts.Token))
                    {
                    }
                });
            });

            // A transaction the session doesn't know of: begun in SQL (both), or on the connection (PostgreSQL, where
            // commands don't need it; SqlClient refuses to run a command without it).
            await InTransactionAsync(provider, connection, async (_, _) =>
            {
                await foreach (var row in byStamp.ReadRowsAsync(big, new ODataReadOptions { Paging = ODataPaging.None }))
                {
                    break;
                }
            }, inSql: true);
            if (provider == "pg")
            {
                await InTransactionAsync(provider, connection, async (_, _) =>
                {
                    await foreach (var row in byStamp.ReadRowsAsync(big, new ODataReadOptions { Paging = ODataPaging.None }))
                    {
                        break;
                    }
                });
            }

            // An ambient transaction the read opens the connection into.
            var scopeMarker = -Random.Shared.Next(1, int.MaxValue);
            using (var scope = new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled))
            {
                await connection.OpenAsync();
                await InsertAsync(provider, connection, null, scopeMarker);
                await connection.CloseAsync();
                await foreach (var row in byStamp.ReadRowsAsync(big, new ODataReadOptions { Paging = ODataPaging.None }))
                {
                    break;
                }

                scope.Complete();
            }

            (await DeleteAsync(provider, connection, scopeMarker)).Should().Be(1, $"{provider}: the ambient transaction committed its row");
        }
    }

    [ParityFact]
    public async Task A_scope_that_doesnt_flow_is_seen_before_the_connection_opens()
    {
        // new TransactionScope() doesn't flow past an await: after an asynchronous open (a fresh pool) the read would not
        // see it, and would cancel a statement on a connection the provider enlisted in it (PostgreSQL then commits nothing).
        await using var sources = await Sources.OpenAsync(db, "pg");
        var big = await sources.BigAsync(200_000);
        var fresh = new NpgsqlConnectionStringBuilder(db.Postgres) { ApplicationName = "oam-scope-" + Guid.NewGuid().ToString("N") }.ConnectionString;
        await using var connection = new NpgsqlConnection(fresh);
        var source = new SqlSource<BigRow>(new PostgresSession(connection), PostgresDialect.Instance, big.Description, []);
        var marker = -Random.Shared.Next(1, int.MaxValue);
        using (var scope = new System.Transactions.TransactionScope())
        {
            var rows = ODataQuery.Parse<BigRow>("$orderby=Id").ReadRowsAsync(source, new ODataReadOptions { Paging = ODataPaging.None }).GetAsyncEnumerator();
            rows.MoveNextAsync().AsTask().GetAwaiter().GetResult().Should().BeTrue();
            rows.DisposeAsync().AsTask().GetAwaiter().GetResult();
            connection.Open();
            using (var insert = new NpgsqlCommand("INSERT INTO parity_big VALUES (" + marker.ToString(CultureInfo.InvariantCulture) + ", 'marker', timestamp '2026-01-01')", connection))
            {
                insert.ExecuteNonQuery();
            }

            connection.Close();
            scope.Complete();
        }

        (await DeleteAsync("pg", connection, marker)).Should().Be(1, "the scope committed its row");
    }

    [ParityFact]
    public async Task An_error_in_the_rows_left_unread_doesnt_replace_how_the_read_ended()
    {
        // On a connection that is already open the rest is drained, not cancelled. An error in it (row 150,000 divides by
        // zero) is told to a caller that left (it may have aborted the caller's transaction), as a read's error is (400);
        // it doesn't replace the read's own ending (here a cancellation).
        foreach (var provider in new[] { "ms", "pg" })
        {
            await using var sources = await Sources.OpenAsync(db, provider);
            var big = await sources.BigAsync(200_000);
            var d = big.Description;
            var failing = new SqlSource<BigRow>(big.Session, big.Dialect, new OpenAutoMapper.Sql.Composition.SqlSourceDescription(d.Name,
                new OpenAutoMapper.Sql.Composition.SqlTemplate([d.Sql.Segments[0].Replace("b.name", provider == "pg" ? "(100 / (b.id - 150000))::varchar(200) AS name" : "CAST(100 / (b.id - 150000) AS nvarchar(200)) AS name", StringComparison.Ordinal)], []), d.Columns), []);
            var byId = ODataQuery.Parse<BigRow>("$orderby=Id");
            await sources.Connection.OpenAsync();
            try
            {
                (await Assert.ThrowsAsync<ODataException>(async () =>
                {
                    await foreach (var row in byId.ReadRowsAsync(failing, new ODataReadOptions { Paging = ODataPaging.None }))
                    {
                        break;
                    }
                })).Status.Should().Be(400, $"{provider}: the rows left unread failed");

                // Only then does it replace the caller's own exception (documented): the transaction may be lost.
                (await Assert.ThrowsAsync<ODataException>(async () =>
                {
                    await foreach (var row in byId.ReadRowsAsync(failing, new ODataReadOptions { Paging = ODataPaging.None }))
                    {
                        throw new TimeZoneNotFoundException("the caller's own");
                    }
                })).Status.Should().Be(400);

                using var cts = new CancellationTokenSource();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                {
                    await foreach (var row in byId.ReadRowsAsync(failing, new ODataReadOptions { Paging = ODataPaging.None }, cts.Token))
                    {
                        cts.Cancel();
                    }
                });
                // On a connection already open, a completed scope isn't read (reading it would throw).
                using (var scope = new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled))
                {
                    scope.Complete();
                    (await byId.CountAsync(failing)).Should().Be(200_000);
                }
            }
            finally
            {
                await sources.Connection.CloseAsync();
            }
        }
    }

    [ParityFact]
    public async Task A_break_whose_unread_rows_abort_the_transaction_is_told()
    {
        // PostgreSQL: the failing row aborts the caller's transaction while the rest is drained; without being told, the
        // caller's COMMIT would save nothing and say nothing.
        await using var sources = await Sources.OpenAsync(db, "pg");
        var big = await sources.BigAsync(200_000);
        var d = big.Description;
        var connection = sources.Connection;
        await connection.OpenAsync();
        try
        {
            await using var transaction = await connection.BeginTransactionAsync();
            var marker = -Random.Shared.Next(1, int.MaxValue);
            await InsertAsync("pg", connection, transaction, marker);
            var failing = new SqlSource<BigRow>(sources.SessionIn(transaction), big.Dialect, new OpenAutoMapper.Sql.Composition.SqlSourceDescription(d.Name,
                new OpenAutoMapper.Sql.Composition.SqlTemplate([d.Sql.Segments[0].Replace("b.name", "(100 / (b.id - 150000))::varchar(200) AS name", StringComparison.Ordinal)], []), d.Columns), []);
            var error = await Assert.ThrowsAsync<ODataException>(async () =>
            {
                await foreach (var row in ODataQuery.Parse<BigRow>("$orderby=Id").ReadRowsAsync(failing, new ODataReadOptions { Paging = ODataPaging.None }))
                {
                    break;
                }
            });
            error.InnerException.Should().BeAssignableTo<System.Data.Common.DbException>("the caller learns why its transaction is gone");
            await transaction.RollbackAsync();
        }
        finally
        {
            await connection.CloseAsync();
        }
    }

    [ParityFact]
    public async Task A_data_error_in_the_page_after_the_count_is_a_400()
    {
        // The page's error surfaces when the reader moves from the count to the page (PostgreSQL), not at ExecuteReader.
        await using var sources = await Sources.OpenAsync(db, "pg");
        var big = await sources.BigAsync(200_000);
        var d = big.Description;
        var failing = new SqlSource<BigRow>(big.Session, big.Dialect, new OpenAutoMapper.Sql.Composition.SqlSourceDescription(d.Name,
            new OpenAutoMapper.Sql.Composition.SqlTemplate([d.Sql.Segments[0].Replace("b.name", "(100 / (b.id - 7))::varchar(200) AS name", StringComparison.Ordinal)], []), d.Columns), []);
        var error = await Assert.ThrowsAsync<ODataException>(() => ODataQuery.Parse<BigRow>("$count=true&$orderby=Name&$top=5").WriteJsonAsync(Stream.Null, failing));
        error.Status.Should().Be(400);
    }

    /// <summary>
    /// Inserts a row in a transaction (the connection's, or begun in SQL with <paramref name="inSql"/>; SQL Server with
    /// XACT_ABORT ON), runs <paramref name="read"/>, commits, and checks the row was saved.
    /// </summary>
    private static async Task InTransactionAsync(string provider, System.Data.Common.DbConnection connection, Func<System.Data.Common.DbTransaction?, int, Task> read, bool inSql = false)
    {
        await connection.OpenAsync();
        try
        {
            if (provider == "ms")
            {
                await ExecuteAsync(connection, null, "SET XACT_ABORT ON");
            }

            var marker = -Random.Shared.Next(1, int.MaxValue);
            System.Data.Common.DbTransaction? transaction = null;
            if (inSql)
            {
                await ExecuteAsync(connection, null, provider == "pg" ? "BEGIN" : "BEGIN TRANSACTION");
            }
            else
            {
                transaction = await connection.BeginTransactionAsync();
            }

            await InsertAsync(provider, connection, transaction, marker);
            await read(transaction, marker);
            if (transaction is null)
            {
                await ExecuteAsync(connection, null, provider == "pg" ? "COMMIT" : "COMMIT TRANSACTION");
            }
            else
            {
                await transaction.CommitAsync();
                await transaction.DisposeAsync();
            }

            (await DeleteAsync(provider, connection, marker)).Should().Be(1, $"{provider}: the row inserted before the read was committed");
        }
        finally
        {
            await connection.CloseAsync();
        }
    }

    private static Task<int> InsertAsync(string provider, System.Data.Common.DbConnection connection, System.Data.Common.DbTransaction? transaction, int marker) =>
        ExecuteAsync(connection, transaction, (provider == "pg" ? "INSERT INTO parity_big VALUES (" : "INSERT INTO dbo.parity_big VALUES (") + marker.ToString(CultureInfo.InvariantCulture)
            + (provider == "pg" ? ", 'marker', timestamp '2026-01-01')" : ", N'marker', '2026-01-01')"));

    private static async Task<int> DeleteAsync(string provider, System.Data.Common.DbConnection connection, int marker)
    {
        var wasOpen = connection.State == System.Data.ConnectionState.Open;
        if (!wasOpen)
        {
            await connection.OpenAsync();
        }

        try
        {
            return await ExecuteAsync(connection, null, (provider == "pg" ? "DELETE FROM parity_big WHERE id = " : "DELETE FROM dbo.parity_big WHERE id = ") + marker.ToString(CultureInfo.InvariantCulture));
        }
        finally
        {
            if (!wasOpen)
            {
                await connection.CloseAsync();
            }
        }
    }

    private static async Task<int> ExecuteAsync(System.Data.Common.DbConnection connection, System.Data.Common.DbTransaction? transaction, string sql)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;

        // nosemgrep: csharp-sqli -- the test's own statements; the only value is a generated integer
        command.CommandText = sql;
        return await command.ExecuteNonQueryAsync();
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

        /// <summary>Each row of <paramref name="big"/> ten times, in key order (a cross join the database streams).</summary>
        public SqlSource<BigRow> Tenfold(SqlSource<BigRow> big)
        {
            var d = big.Description;
            var sql = d.Sql.Segments[0] + (_postgres ? " CROSS JOIN generate_series(1, 10) AS v(n)" : " CROSS JOIN (VALUES (1), (2), (3), (4), (5), (6), (7), (8), (9), (10)) AS v(n)");
            var description = new OpenAutoMapper.Sql.Composition.SqlSourceDescription("Parity.Tenfold", new OpenAutoMapper.Sql.Composition.SqlTemplate([sql], []), d.Columns);
            return new SqlSource<BigRow>(big.Session, big.Dialect, description, []);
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
