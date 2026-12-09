using System.Data;
using System.Data.Common;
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
/// An OData request composed around a base query (<see cref="ODataQuery{T}.ApplyTo"/>). An OData service runs it
/// (count, expanded children and page in one round trip); without one, <see cref="ToListAsync"/> materializes the page.
/// </summary>
public sealed class ODataSqlQuery<T>
    where T : IODataEntity<T>
{
    private readonly ODataQuery<T> _query;
    private readonly SqlSource<T> _source;
    private readonly Func<ODataEntityType, NavigationSource>? _navigations;

    /// <param name="navigations">
    /// The source of the entity set mapped for a navigation's target type, built for the request (hosting); null
    /// without an OData service, where a request that names a navigation is refused.
    /// </param>
    internal ODataSqlQuery(ODataQuery<T> query, SqlSource<T> source, Func<ODataEntityType, NavigationSource>? navigations)
    {
        _query = query;
        _source = source;
        _navigations = navigations;
    }

    internal Language.ODataQueryPlan Plan => _query.Plan;

    /// <summary>The statements of one round trip (tests and logs).</summary>
    internal ComposedBatch Compose(int take, bool fetchOneMore, CancellationToken cancellationToken = default) =>
        new SqlComposer(_query.Plan, _source, new NavigationSources(_navigations, T.EntityType, () => NavigationSource.Of(_source))).Compose(take, fetchOneMore, cancellationToken);

    /// <summary>
    /// Runs the page (at most the page size, or <c>$top</c>) and materializes view models with <c>T.Read</c>: members
    /// outside <c>$select</c> keep their defaults. <c>$expand</c>, <c>$apply</c>, <c>$count</c> and <c>any</c>/<c>all</c>
    /// need an OData service (navigations read the entity sets it maps); here they are an <see cref="ODataException"/>
    /// (400 NotSupported).
    /// </summary>
    public async Task<List<T>> ToListAsync(CancellationToken cancellationToken = default)
    {
        var plan = _query.Plan;
        if (plan.Expand.Length > 0)
        {
            throw ODataException.NotSupported("$expand with ToListAsync (it fills scalar members only)", "$expand");
        }

        if (plan.Apply is not null)
        {
            throw ODataException.NotSupported("$apply with ToListAsync", "$apply");
        }

        if (plan.Count || plan.Kind != ODataRequestKind.Collection)
        {
            throw ODataException.NotSupported("$count with ToListAsync", "$count");
        }

        var take = Math.Min(plan.Top ?? int.MaxValue, _query.Request.PageSize);
        var batch = Compose(take, fetchOneMore: false, cancellationToken);
        var list = new List<T>();
        if (batch.Statements.Count == 0)
        {
            return list;
        }

        var connection = _source.Session.Connection;
        var opened = await EnsureOpenAsync(connection, cancellationToken).ConfigureAwait(false);
        try
        {
            var composed = await _source.Dialect.ExecuteReaderAsync(_source.Session, batch.Statements, batch.BatchScope, cancellationToken).ConfigureAwait(false);
            await using (composed.ConfigureAwait(false))
            {
                var r = composed.Reader;
                var ordinals = batch.Page.Ordinals;
                while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    list.Add(T.Read(r, ordinals));
                }
            }
        }
        catch (DbException e) when (_source.Dialect.IsDataError(e))
        {
            throw DataError(e);
        }
        catch (DbException e) when (!cancellationToken.IsCancellationRequested && _source.Dialect.IsTimeout(e))
        {
            throw Timeout(e);
        }
        finally
        {
            if (opened)
            {
                await connection.CloseAsync().ConfigureAwait(false);
            }
        }

        return list;
    }

    private static async Task<bool> EnsureOpenAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        if (connection.State == ConnectionState.Open)
        {
            return false;
        }

        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static ODataException DataError(DbException e) =>
        new(400, "DataError", "The database could not evaluate the query over the data (for example a division by zero, an arithmetic overflow or an invalid function argument).", null, e);

    /// <summary>A command that ran past its timeout: the service is busy with it, not broken, so a 503.</summary>
    private static ODataException Timeout(DbException e) =>
        new(503, "QueryTimeout", "The query took longer than the service allows; ask for less (a narrower $filter, a smaller $top, fewer $expand).", null, e);

    /// <summary>
    /// Runs the request in one round trip and writes the whole response into a pooled buffer, so that any error before
    /// the end still becomes a proper status. What it buffers is bounded by <see cref="ODataLimits.MaxResponseRows"/> and
    /// <see cref="ODataLimits.MaxResponseBytes"/>.
    /// </summary>
    internal async Task<ODataResponse> ExecuteAsync(Action<IReadOnlyList<ComposedStatement>>? log, CancellationToken cancellationToken)
    {
        var plan = _query.Plan;
        var request = _query.Request;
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
            take = Math.Min(limit, request.PageSize);
            fetchOneMore = limit > take;
        }

        var batch = Compose(take, fetchOneMore, cancellationToken);
        log?.Invoke(batch.Statements);

        var body = new PooledBufferWriter();
        try
        {
            if (batch.Statements.Count == 0)
            {
                // $top=0 without $count: nothing to ask the database.
                await WriteCollectionAsync(body, null, null, batch, [], new ResponseBudget(plan.Limits), cancellationToken).ConfigureAwait(false);
                return new ODataResponse(200, ODataJson.ContentType, body);
            }

            // Opening the connection stays outside the classification: a connect or pool timeout is the server's
            // failure (a 500, logged with its stack), not a query the client should narrow.
            var connection = _source.Session.Connection;
            var opened = await EnsureOpenAsync(connection, cancellationToken).ConfigureAwait(false);
            try
            {
                var composed = await _source.Dialect.ExecuteReaderAsync(_source.Session, batch.Statements, batch.BatchScope, cancellationToken).ConfigureAwait(false);
                await using (composed.ConfigureAwait(false))
                {
                    return await ReadAsync(composed.Reader, batch, body, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (DbException e) when (_source.Dialect.IsDataError(e))
            {
                throw DataError(e);
            }
            catch (DbException e) when (!cancellationToken.IsCancellationRequested && _source.Dialect.IsTimeout(e))
            {
                throw Timeout(e);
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

    private async Task<ODataResponse> ReadAsync(DbDataReader r, ComposedBatch batch, PooledBufferWriter body, CancellationToken ct)
    {
        var plan = _query.Plan;
        var first = true;
        async Task NextResultAsync()
        {
            if (!first && !await r.NextResultAsync(ct).ConfigureAwait(false))
            {
                throw new InvalidOperationException("Missing result set.");
            }

            first = false;
        }

        long? count = null;
        if (batch.HasCount)
        {
            await NextResultAsync().ConfigureAwait(false);
            await r.ReadAsync(ct).ConfigureAwait(false);
            count = r.GetInt64(0);
        }

        if (plan.Kind == ODataRequestKind.Count)
        {
            Encoding.UTF8.GetBytes(count!.Value.ToString(CultureInfo.InvariantCulture), body);
            return new ODataResponse(200, "text/plain", body);
        }

        var budget = new ResponseBudget(plan.Limits);
        var buffers = new Dictionary<ExpandNode, ChildBuffer>();
        foreach (var (node, layout) in batch.Children)
        {
            await NextResultAsync().ConfigureAwait(false);
            var buffer = node.Source.CreateBuffer(node, layout, node.Children.Select(c => buffers[c]).ToArray());
            await buffer.ReadAsync(r, budget, ct).ConfigureAwait(false);
            buffers[node] = buffer;
        }

        var roots = batch.RootNodes.Select(n => buffers.GetValueOrDefault(n)!).ToArray();
        if (batch.HasPage)
        {
            await NextResultAsync().ConfigureAwait(false);
        }

        if (plan.Kind == ODataRequestKind.Entity)
        {
            if (!batch.HasPage || !await r.ReadAsync(ct).ConfigureAwait(false))
            {
                throw new ODataException(404, "NotFound", $"No {_query.Request.EntitySet} entity has that key.");
            }

            budget.Row(null);
            using var w = new Utf8JsonWriter(body);
            w.WriteStartObject();
            w.WriteString(ODataJson.Context, ContextUrl(entity: true));
            WriteRow(w, r, batch, roots);
            w.WriteEndObject();
            w.Flush();
            budget.Bytes(body.WrittenCount);
            return new ODataResponse(200, ODataJson.ContentType, body);
        }

        await WriteCollectionAsync(body, batch.HasPage ? r : null, count, batch, roots, budget, ct).ConfigureAwait(false);
        return new ODataResponse(200, ODataJson.ContentType, body);
    }

    private async Task WriteCollectionAsync(PooledBufferWriter body, DbDataReader? r, long? count, ComposedBatch batch, ChildBuffer[] roots, ResponseBudget budget, CancellationToken ct)
    {
        var plan = _query.Plan;
        using var w = new Utf8JsonWriter(body);
        w.WriteStartObject();
        w.WriteString(ODataJson.Context, ContextUrl(entity: false));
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
                WriteRow(w, r, batch, roots);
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

    private void WriteRow(Utf8JsonWriter w, DbDataReader r, ComposedBatch batch, ChildBuffer[] roots)
    {
        if (_query.Plan.Apply is not null)
        {
            foreach (var (m, ordinal) in batch.Page.ApplyColumns)
            {
                ODataJson.WriteMember(w, r, ordinal, m);
            }

            return;
        }

        T.WriteSelected(w, r, batch.Page.Ordinals);
        for (var i = 0; i < roots.Length; i++)
        {
            roots[i].WriteFor(w, r, batch.Page.ParentKeyOrdinals[i]);
        }
    }

    private string ContextUrl(bool entity)
    {
        var plan = _query.Plan;
        var sb = new StringBuilder(_query.Request.ServiceRoot).Append("/$metadata#").Append(_query.Request.EntitySet);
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
        var plan = _query.Plan;
        var sb = new StringBuilder(_query.Request.RequestUrl).Append('?');
        var n = 0;
        foreach (var (name, value) in _query.Request.RawQuery)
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

        sb.Append(n > 0 ? "&" : "").Append("%24skip=").Append((plan.Skip + returned).ToString(CultureInfo.InvariantCulture));
        return sb.ToString();
    }
}

/// <summary>A finished response: status, content type and the body in a pooled buffer (dispose to return it).</summary>
internal sealed class ODataResponse(int status, string contentType, PooledBufferWriter body) : IDisposable
{
    public int Status { get; } = status;

    public string ContentType { get; } = contentType;

    public ReadOnlyMemory<byte> Body => body.WrittenMemory;

    public void Dispose() => body.Dispose();
}
