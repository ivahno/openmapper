using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Linq.Expressions;
using System.Text;
using System.Text.Json;
using OpenAutoMapper.OData.Composition;
using OpenAutoMapper.OData.Json;
using OpenAutoMapper.OData.Language;
using OpenAutoMapper.Sql;
using OpenAutoMapper.Sql.Composition;

namespace OpenAutoMapper.OData;

/// <summary>
/// An OData request composed around a base query (<see cref="ODataQuery{T}.ApplyTo"/>). Declare the child source of
/// each navigation the request may name with <c>Expand</c>; hosting runs it (one round trip: count, children, page),
/// or <see cref="ToListAsync"/> materializes the page without HTTP.
/// </summary>
public sealed class ODataSqlQuery<T>
    where T : IODataEntity<T>
{
    private readonly ODataQuery<T> _query;
    private readonly SqlSource<T> _source;
    // Keyed by the navigation's declaring type and name, so nothing depends on generated code caching one instance.
    private readonly Dictionary<(string Type, string Navigation), Expansion> _expansions = [];

    internal ODataSqlQuery(ODataQuery<T> query, SqlSource<T> source)
    {
        _query = query;
        _source = source;
    }

    /// <summary>
    /// Declares the child source of a collection navigation of <typeparamref name="T"/>: used for <c>$expand</c> and
    /// for <c>any</c>/<c>all</c>, only when the request names the navigation. Children match on
    /// <paramref name="parentKey"/> = <paramref name="childKey"/>. The lambdas are only read (member names), never compiled.
    /// </summary>
    public ODataSqlQuery<T> Expand<TChild, TParentKey, TChildKey>(
        Expression<Func<T, IEnumerable<TChild>>> navigation,
        SqlSource<TChild> source,
        Expression<Func<T, TParentKey>> parentKey,
        Expression<Func<TChild, TChildKey>> childKey)
        where TChild : IODataEntity<TChild> =>
        Add<T, TChild>(navigation, source, parentKey, childKey, collection: true);

    /// <summary>Declares the child source of a single-valued navigation of <typeparamref name="T"/> (<c>"Customer": {…}</c> or null).</summary>
    public ODataSqlQuery<T> Expand<TChild, TParentKey, TChildKey>(
        Expression<Func<T, TChild?>> navigation,
        SqlSource<TChild> source,
        Expression<Func<T, TParentKey>> parentKey,
        Expression<Func<TChild, TChildKey>> childKey)
        where TChild : IODataEntity<TChild> =>
        Add<T, TChild>(navigation, source, parentKey, childKey, collection: false);

    /// <summary>
    /// Declares the child source of a collection navigation of another entity type, for nested <c>$expand</c>:
    /// <c>.Expand((OrderLineDto l) => l.Parts, …)</c>.
    /// </summary>
    public ODataSqlQuery<T> Expand<TParent, TChild, TParentKey, TChildKey>(
        Expression<Func<TParent, IEnumerable<TChild>>> navigation,
        SqlSource<TChild> source,
        Expression<Func<TParent, TParentKey>> parentKey,
        Expression<Func<TChild, TChildKey>> childKey)
        where TParent : IODataEntity<TParent>
        where TChild : IODataEntity<TChild> =>
        Add<TParent, TChild>(navigation, source, parentKey, childKey, collection: true);

    /// <summary>Declares the child source of a single-valued navigation of another entity type, for nested <c>$expand</c>.</summary>
    public ODataSqlQuery<T> Expand<TParent, TChild, TParentKey, TChildKey>(
        Expression<Func<TParent, TChild?>> navigation,
        SqlSource<TChild> source,
        Expression<Func<TParent, TParentKey>> parentKey,
        Expression<Func<TChild, TChildKey>> childKey)
        where TParent : IODataEntity<TParent>
        where TChild : IODataEntity<TChild> =>
        Add<TParent, TChild>(navigation, source, parentKey, childKey, collection: false);

    private ODataSqlQuery<T> Add<TParent, TChild>(LambdaExpression navigation, SqlSource<TChild> source, LambdaExpression parentKey, LambdaExpression childKey, bool collection)
        where TParent : IODataEntity<TParent>
        where TChild : IODataEntity<TChild>
    {
        ArgumentNullException.ThrowIfNull(navigation);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(parentKey);
        ArgumentNullException.ThrowIfNull(childKey);
        var parentType = TParent.EntityType;
        var childType = TChild.EntityType;
        var navName = MemberName(navigation);
        var nav = Array.Find(parentType.Navigations, n => n.ClrName == navName)
            ?? throw new InvalidOperationException($"'{navName}' is not a navigation of {parentType.Name}.");
        if (nav.IsCollection != collection || nav.Target.FullName != childType.FullName)
        {
            throw new InvalidOperationException($"'{navName}' of {parentType.Name} navigates to {(nav.IsCollection ? "a collection of " : "")}{nav.Target.Name}.");
        }

        var pk = ByClrName(parentType, MemberName(parentKey));
        var ck = ByClrName(childType, MemberName(childKey));
        var keysMatch = RowKey.IsSupported(pk.Kind) && RowKey.IsSupported(ck.Kind)
            && (ValueKinds.IsIntegral(pk.Kind) ? ValueKinds.IsIntegral(ck.Kind) : pk.Kind == ck.Kind)
            && pk.Enum is null && ck.Enum is null;
        if (!keysMatch)
        {
            throw new InvalidOperationException($"The keys of '{navName}' must both be integers, strings or GUIDs ({pk.Name} is {pk.EdmType}, {ck.Name} is {ck.EdmType}).");
        }

        if (source.Session != _source.Session || source.Dialect != _source.Dialect)
        {
            throw new InvalidOperationException($"The source of '{navName}' must use the same session as the entity set's source (one round trip on one connection).");
        }

        _expansions[(parentType.FullName, nav.Name)] = new Expansion(nav, source, pk, ck, collection
            ? static (node, layout, nested) => new CollectionBuffer<TChild>(node, layout, nested)
            : static (node, layout, nested) => new SingleBuffer<TChild>(node, layout, nested));
        return this;
    }

    internal Language.ODataQueryPlan Plan => _query.Plan;

    /// <summary>The statements of one round trip (tests and logs).</summary>
    internal ComposedBatch Compose(int take, bool fetchOneMore, CancellationToken cancellationToken = default) =>
        new SqlComposer(_query.Plan, _source, _expansions).Compose(take, fetchOneMore, cancellationToken);

    private static ODataMember ByClrName(ODataEntityType type, string clrName) =>
        Array.Find(type.Members, m => m.ClrName == clrName)
        ?? throw new InvalidOperationException($"'{clrName}' is not a scalar member of {type.Name}.");

    private static string MemberName(LambdaExpression e)
    {
        var body = e.Body is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } u ? u.Operand : e.Body;
        return body is MemberExpression { Expression: ParameterExpression } m
            ? m.Member.Name
            : throw new InvalidOperationException($"Expected a member of the lambda's parameter, like o => o.Id; got {e.Body}.");
    }

    /// <summary>
    /// Runs the page (at most the page size, or <c>$top</c>) and materializes view models with <c>T.Read</c>: members
    /// outside <c>$select</c> keep their defaults. <c>$expand</c>, <c>$apply</c> and <c>$count</c> need the HTTP result.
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
            var buffer = node.Expansion.CreateBuffer(node, layout, node.Children.Select(c => buffers[c]).ToArray());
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
            foreach (var (m, ordinal, enumAsText) in batch.Page.ApplyColumns)
            {
                w.WritePropertyName(m.JsonName);
                ODataJson.WriteValue(w, r, ordinal, m.Kind, m.Enum, enumAsText);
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
