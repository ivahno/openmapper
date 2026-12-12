using System.Buffers.Text;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using OpenAutoMapper.OData.Composition;
using OpenAutoMapper.OData.Json;
using OpenAutoMapper.OData.Language;
using OpenAutoMapper.Sql;
using OpenAutoMapper.Sql.Composition;

namespace OpenAutoMapper.OData;

/// <summary>
/// A validated OData request for the entity type <typeparamref name="T"/> (<c>$select $filter $orderby $top $skip
/// $count $expand $apply</c> and parameter aliases, ADR 0004 D6), composed around a base query (ADR 0004 D3): an OData
/// service runs it (count, expanded children and page in one round trip). Nothing runs until it executes.
/// </summary>
internal sealed class ODataSqlQuery<T>
    where T : IODataEntity<T>
{
    private readonly ODataRequestInfo _request;
    private readonly SqlSource<T> _source;
    private readonly Func<ODataEntityType, NavigationSource> _navigations;
    private List<ODataKey>? _keys;

    /// <param name="plan">The request's options, from <see cref="Parse"/>.</param>
    /// <param name="request">What the response needs to know about the request.</param>
    /// <param name="source">The base query.</param>
    /// <param name="navigations">The source of the entity set mapped for a navigation's target type, built for the request.</param>
    internal ODataSqlQuery(ODataQueryPlan plan, ODataRequestInfo request, SqlSource<T> source, Func<ODataEntityType, NavigationSource> navigations)
    {
        ArgumentNullException.ThrowIfNull(source);
        Plan = plan;
        _request = request;
        _source = source;
        _navigations = navigations;
    }

    internal ODataQueryPlan Plan { get; }

    /// <summary>
    /// Parses a request's options against <typeparamref name="T"/>'s member table. Every client mistake is an
    /// <see cref="ODataException"/>.
    /// </summary>
    internal static ODataQueryPlan Parse(IReadOnlyList<KeyValuePair<string, string>> raw, ODataRequestKind kind, string? key, ODataLimits limits, ODataTimeZone? zone = null)
    {
        var (options, aliases) = ODataParser.Collect(raw);
        return ODataParser.Parse(T.EntityType, options, aliases, kind, key, limits, zone);
    }

    /// <summary>The statements of one round trip (tests and logs).</summary>
    internal ComposedBatch Compose(int take, bool fetchOneMore, CancellationToken cancellationToken = default) =>
        Compose(take, fetchOneMore, describe: true, cancellationToken);

    private ComposedBatch Compose(int take, bool fetchOneMore, bool describe, CancellationToken cancellationToken) =>
        new SqlComposer(Plan, _source, new NavigationSources(_navigations, T.EntityType, NavigationSource.Of(_source))).Compose(take, fetchOneMore, describe, cancellationToken: cancellationToken);

    /// <summary>
    /// Runs the request in one round trip and writes the whole response into a chunked pooled buffer, so that any error
    /// before the end still becomes a proper status. What it buffers is bounded by <see cref="ODataLimits.MaxResponseRows"/>
    /// and <see cref="ODataLimits.MaxResponseBytes"/>.
    /// </summary>
    internal Task<ODataResponse> ExecuteAsync(Action<IReadOnlyList<ComposedStatement>>? log, CancellationToken cancellationToken) =>
        ExecuteAsync(log, readKeys: false, cancellationToken);

    /// <param name="readKeys">Collect the written rows' keys (<see cref="ODataResponse.Keys"/>) for a page hook.</param>
    internal async Task<ODataResponse> ExecuteAsync(Action<IReadOnlyList<ComposedStatement>>? log, bool readKeys, CancellationToken cancellationToken)
    {
        _keys = readKeys && Plan.Apply is null && Plan.Kind != ODataRequestKind.Count ? [] : null;
        var plan = Plan;
        int take;
        bool fetchOneMore;
        if (plan.Kind == ODataRequestKind.Entity)
        {
            take = 1;
            fetchOneMore = false;
        }
        else
        {
            var limit = plan.Top ?? int.MaxValue;
            take = Math.Min(limit, _request.PageSize);
            fetchOneMore = limit > take;
        }

        var batch = new SqlComposer(plan, _source, new NavigationSources(_navigations, T.EntityType, NavigationSource.Of(_source)))
            .Compose(take, fetchOneMore, describe: log is not null, readKeys: _keys is not null, cancellationToken: cancellationToken);
        log?.Invoke(batch.Statements);

        var budget = new ResponseBudget(plan.Limits);
        var body = new PooledBufferWriter(plan.Kind == ODataRequestKind.Count ? 64 : 16 * 1024, budget.Bytes);
        try
        {
            if (batch.Statements.Count == 0)
            {
                // $top=0 without $count: nothing to ask the database.
                await WriteCollectionAsync(body, null, null, batch, [], null, budget, cancellationToken).ConfigureAwait(false);
                return new ODataResponse(ODataJson.ContentType, body) { Keys = _keys };
            }

            // A page hook's key is read after the row: in column order when the query adds it after the selected columns,
            // not when $select has it (the writer read it already), which then reads without SequentialAccess.
            var sequential = _keys is null || KeysFollowRow(batch.Page) ? CommandBehavior.SequentialAccess : CommandBehavior.Default;
            var behavior = batch.Statements.Count == 1 && batch.Children.Count == 0
                ? plan.Kind is ODataRequestKind.Count or ODataRequestKind.Entity
                    ? CommandBehavior.SingleResult | CommandBehavior.SingleRow | sequential
                    : CommandBehavior.SingleResult | sequential
                : CommandBehavior.Default;

            var connection = _source.Session.Connection;
            var opened = await ODataExecution.OpenAsync(_source.Dialect, connection, cancellationToken).ConfigureAwait(false);
            try
            {
                var composed = await _source.Dialect.ExecuteReaderAsync(_source.Session, batch.Statements, batch.BatchScope, behavior, cancellationToken).ConfigureAwait(false);
                await using (composed.ConfigureAwait(false))
                {
                    return await ReadAsync(composed.Reader, batch, body, budget, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (DbException e) when (_source.Dialect.IsDataError(e))
            {
                throw ODataExecution.DataError(e);
            }
            catch (DbException e) when (!cancellationToken.IsCancellationRequested && _source.Dialect.IsTimeout(e))
            {
                throw ODataExecution.Timeout(e);
            }
            finally
            {
                if (opened)
                {
                    await connection.CloseAsync().ConfigureAwait(false);
                }
            }
        }
        catch
        {
            body.Dispose();
            throw;
        }
    }

    private async Task<ODataResponse> ReadAsync(DbDataReader r, ComposedBatch batch, PooledBufferWriter body, ResponseBudget budget, CancellationToken ct)
    {
        var plan = Plan;
        var first = true;

        long? count = null;
        if (batch.HasCount)
        {
            first = false;
            await r.ReadAsync(ct).ConfigureAwait(false);
            count = r.GetInt64(0);
        }

        if (plan.Kind == ODataRequestKind.Count)
        {
            var span = body.GetSpan(24);
            Utf8Formatter.TryFormat(count!.Value, span, out var written);
            body.Advance(written);
            return new ODataResponse("text/plain", body);
        }

        ChildBuffer[] roots = [];
        List<ChildBuffer>? ownedBuffers = null;
        try
        {
            if (batch.Children.Count > 0)
            {
                var buffers = new Dictionary<ExpandNode, ChildBuffer>(batch.Children.Count);
                ownedBuffers = new List<ChildBuffer>(batch.Children.Count);
                for (var i = 0; i < batch.Children.Count; i++)
                {
                    var (node, layout) = batch.Children[i];
                    if (!first && !await r.NextResultAsync(ct).ConfigureAwait(false))
                    {
                        throw new InvalidOperationException("Missing result set.");
                    }

                    first = false;
                    ChildBuffer[] nested;
                    if (node.Children.Length == 0)
                    {
                        nested = [];
                    }
                    else
                    {
                        nested = new ChildBuffer[node.Children.Length];
                        for (var j = 0; j < node.Children.Length; j++)
                        {
                            nested[j] = buffers[node.Children[j]];
                        }
                    }

                    var buffer = node.Source.CreateBuffer(node, layout, nested);
                    ownedBuffers.Add(buffer);
                    await buffer.ReadAsync(r, budget, ct).ConfigureAwait(false);
                    buffers[node] = buffer;
                }

                roots = new ChildBuffer[batch.RootNodes.Length];
                for (var i = 0; i < batch.RootNodes.Length; i++)
                {
                    roots[i] = buffers[batch.RootNodes[i]];
                }
            }

            if (batch.HasPage)
            {
                if (!first && !await r.NextResultAsync(ct).ConfigureAwait(false))
                {
                    throw new InvalidOperationException("Missing result set.");
                }
            }

            var zoned = plan.Apply is null ? ODataJson.SelectForZone<T>(batch.Page.Ordinals, plan.DateTimeZone) : null;
            if (plan.Kind == ODataRequestKind.Entity)
            {
                if (!batch.HasPage || !await r.ReadAsync(ct).ConfigureAwait(false))
                {
                    throw new ODataException(404, "NotFound", $"No {_request.EntitySet} entity has that key.");
                }

                budget.Row(null);
                using var w = new Utf8JsonWriter(body);
                w.WriteStartObject();
                WriteContext(w, entity: true);
                WriteRow(w, r, batch, roots, zoned);
                w.WriteEndObject();
                w.Flush();
                budget.Bytes(body.TotalBytes);
                return new ODataResponse(ODataJson.ContentType, body) { Keys = _keys };
            }

            await WriteCollectionAsync(body, batch.HasPage ? r : null, count, batch, roots, zoned, budget, ct).ConfigureAwait(false);
            return new ODataResponse(ODataJson.ContentType, body) { Keys = _keys };
        }
        finally
        {
            if (ownedBuffers is not null)
            {
                for (var i = 0; i < ownedBuffers.Count; i++)
                {
                    ownedBuffers[i].Dispose();
                }
            }
        }
    }

    private async Task WriteCollectionAsync(PooledBufferWriter body, DbDataReader? r, long? count, ComposedBatch batch, ChildBuffer[] roots, (int Ordinal, ODataMember Member)[]? zoned, ResponseBudget budget, CancellationToken ct)
    {
        var plan = Plan;
        using var w = new Utf8JsonWriter(body);
        w.WriteStartObject();
        WriteContext(w, entity: false);
        if (count is { } c)
        {
            w.WriteNumber(ODataJson.Count, c);
        }

        w.WriteStartArray(ODataJson.Value);
        var written = 0;
        var more = false;
        if (r is not null)
        {
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                if (written == batch.Take)
                {
                    more = true;
                    break;
                }

                budget.Row(null);
                w.WriteStartObject();
                WriteRow(w, r, batch, roots, zoned);
                w.WriteEndObject();
                written++;
                budget.Bytes(w.BytesCommitted + w.BytesPending);
            }
        }

        w.WriteEndArray();
        if (more && plan.Kind == ODataRequestKind.Collection)
        {
            w.WriteString(ODataJson.NextLink, NextLink(written));
        }

        w.WriteEndObject();
        w.Flush();
    }

    /// <summary>Every key column comes after every column the row writer reads (none of them is selected).</summary>
    private static bool KeysFollowRow(RowLayout page)
    {
        var last = -1;
        foreach (var ordinal in page.Ordinals)
        {
            last = Math.Max(last, ordinal);
        }

        foreach (var ordinal in page.ParentKeyOrdinals)
        {
            last = Math.Max(last, ordinal);
        }

        foreach (var ordinal in page.KeyOrdinals)
        {
            if (ordinal <= last)
            {
                return false;
            }

            last = ordinal;
        }

        return true;
    }

    private void WriteRow(Utf8JsonWriter w, DbDataReader r, ComposedBatch batch, ChildBuffer[] roots, (int Ordinal, ODataMember Member)[]? zoned)
    {
        WriteRowColumns(w, r, batch, roots, zoned);
        if (_keys is not null)
        {
            // After the row, so a key the query adds after the selected columns keeps the read in column order. A key
            // column may hold NULL (a view's LEFT JOIN): the row was written, so the key is null rather than a 500.
            var key = batch.Page.KeyOrdinals;
            var members = T.EntityType.KeyMembers;
            var values = new object?[key.Length];
            for (var i = 0; i < key.Length; i++)
            {
                values[i] = r.IsDBNull(key[i]) ? null : ODataRow.Read(r, key[i], members[i]);
            }

            _keys.Add(ODataKey.FromOwned(values));
        }
    }

    private void WriteRowColumns(Utf8JsonWriter w, DbDataReader r, ComposedBatch batch, ChildBuffer[] roots, (int Ordinal, ODataMember Member)[]? zoned)
    {
        if (Plan.Apply is not null)
        {
            foreach (var (m, ordinal) in batch.Page.ApplyColumns)
            {
                ODataJson.WriteMember(w, r, ordinal, m, Plan.DateTimeZone);
            }

            return;
        }

        ODataJson.WriteSelected<T>(w, r, batch.Page.Ordinals, zoned, Plan.DateTimeZone);
        for (var i = 0; i < roots.Length; i++)
        {
            roots[i].WriteFor(w, r, batch.Page.ParentKeyOrdinals[i]);
        }
    }

    private void WriteContext(Utf8JsonWriter w, bool entity)
    {
        var plan = Plan;
        if (!plan.SelectExplicit && plan.Apply is null && plan.Expand.Length == 0)
        {
            if (entity && _request.DefaultEntityContext is { } entityCtx)
            {
                w.WriteString(ODataJson.Context, entityCtx);
                return;
            }

            if (!entity && _request.DefaultCollectionContext is { } collectionCtx)
            {
                w.WriteString(ODataJson.Context, collectionCtx);
                return;
            }
        }

        w.WriteString(ODataJson.Context, ContextUrl(entity));
    }

    private string ContextUrl(bool entity)
    {
        var plan = Plan;
        var sb = new StringBuilder(_request.ServiceRoot).Append("/$metadata#").Append(_request.EntitySet);
        if (plan.SelectExplicit || plan.Apply is not null || plan.Expand.Length > 0)
        {
            sb.Append('(');
            AppendSelection(sb, plan.Select, plan.Expand);
            sb.Append(')');
        }

        if (entity)
        {
            sb.Append("/$entity");
        }

        return sb.ToString();
    }

    private static void AppendSelection(StringBuilder sb, ODataMember[] select, ExpandSpec[] expand)
    {
        var n = 0;
        foreach (var m in select)
        {
            sb.Append(n++ > 0 ? "," : "").Append(m.Name);
        }

        foreach (var e in expand)
        {
            sb.Append(n++ > 0 ? "," : "").Append(e.Navigation.Name).Append('(');
            AppendSelection(sb, e.Select, e.Expand);
            sb.Append(')');
        }
    }

    /// <summary>The same request with $skip advanced by the rows returned (and $top reduced by them, if given).</summary>
    private string NextLink(int returned)
    {
        var plan = Plan;
        var sb = new StringBuilder(_request.RequestUrl).Append('?');
        var n = 0;
        foreach (var (name, value) in _request.RawQuery)
        {
            if (!name.StartsWith('@') && ODataParser.Canonical(name) is "skip" or "top")
            {
                continue;
            }

            sb.Append(n++ > 0 ? "&" : "").Append(Uri.EscapeDataString(name)).Append('=').Append(Uri.EscapeDataString(value));
        }

        if (plan.Top is { } top)
        {
            sb.Append(n++ > 0 ? "&" : "").Append("%24top=").Append((top - returned).ToString(CultureInfo.InvariantCulture));
        }

        sb.Append(n > 0 ? "&" : "").Append("%24skip=").Append(((long)plan.Skip + returned).ToString(CultureInfo.InvariantCulture));
        return sb.ToString();
    }
}

/// <summary>What running a composed request shares between the service and queries without HTTP.</summary>
internal static class ODataExecution
{
    /// <summary>
    /// Opens the session's connection unless it is open already (true when this opened it). No connection in time (the
    /// pool is exhausted, the server doesn't answer) is a 503 with Retry-After: the service is busy, the request is fine;
    /// other failures (a refused connection, a configuration error) stay the server's (500).
    /// </summary>
    public static async ValueTask<bool> OpenAsync(ISqlDialect dialect, DbConnection connection, CancellationToken cancellationToken)
    {
        if (connection.State == ConnectionState.Open)
        {
            return false;
        }

        var started = Stopwatch.GetTimestamp();
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested && dialect.IsOpenTimeout(e, connection, Stopwatch.GetElapsedTime(started)))
        {
            throw new ODataException(503, "ServiceUnavailable", "The service is busy; try again shortly.", null, e) { RetryAfterSeconds = 1 };
        }
    }

    public static ODataException DataError(DbException e) =>
        new(400, "DataError", "The database could not evaluate the query over the data (for example a division by zero, an arithmetic overflow or an invalid function argument).", null, e);

    /// <summary>A command that ran past its timeout: the service is busy with it, not broken, so a 503.</summary>
    public static ODataException Timeout(DbException e) =>
        new(503, "QueryTimeout", "The query took longer than the service allows; ask for less (a narrower $filter, a smaller $top, fewer $expand).", null, e);
}

/// <summary>A finished response (a 200): content type and the body in a pooled buffer (dispose to return it).</summary>
internal sealed class ODataResponse(string contentType, PooledBufferWriter body) : IDisposable
{
    public string ContentType { get; } = contentType;

    public long ContentLength => body.TotalBytes;

    public ReadOnlyMemory<byte> Body => body.WrittenMemory;

    /// <summary>The written top-level rows' keys, when a page hook asked for them.</summary>
    public IReadOnlyList<ODataKey>? Keys { get; init; }

    public Task WriteToAsync(Stream stream, CancellationToken ct) => body.WriteToAsync(stream, ct);

    public void Dispose() => body.Dispose();
}

/// <summary>What the response needs to know about the request: URLs, the raw options (for nextLink), the page size.</summary>
internal sealed class ODataRequestInfo
{
    /// <summary>The configured absolute service root, or /pathbase/prefix; without a trailing '/'.</summary>
    public required string ServiceRoot { get; init; }

    public required string EntitySet { get; init; }

    /// <summary>The collection's URL without a query string (path-absolute unless a service root is configured).</summary>
    public required string RequestUrl { get; init; }

    public required IReadOnlyList<KeyValuePair<string, string>> RawQuery { get; init; }

    public required int PageSize { get; init; }

    public JsonEncodedText? DefaultCollectionContext { get; init; }

    public JsonEncodedText? DefaultEntityContext { get; init; }
}
