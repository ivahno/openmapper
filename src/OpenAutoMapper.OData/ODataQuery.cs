using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using OpenAutoMapper.OData.Composition;
using OpenAutoMapper.OData.Json;
using OpenAutoMapper.OData.Language;
using OpenAutoMapper.Sql;
using OpenAutoMapper.Sql.Composition;

namespace OpenAutoMapper.OData;

/// <summary>
/// OData queries without HTTP (1.3.2): the options of a request (a grid's URL), parsed and validated as the service does
/// them, then run over a base query to count, to read the matching rows' selected members, or to write them as JSON.
/// For exports and reports that reuse a grid's filter and sort.
/// </summary>
public static class ODataQuery
{
    /// <summary>
    /// Parses a request's query options (<c>httpContext.Request.Query</c>) against <typeparamref name="T"/>'s members:
    /// <c>$filter</c>, <c>$orderby</c>, <c>$select</c>, <c>$top</c>, <c>$skip</c>, <c>$count</c> and parameter aliases, with
    /// the parser, limits and errors of the service; <c>$expand</c> and <c>$apply</c> are a 400 here. The options' time
    /// zone converts literals compared with DateTime members, as the service does; their service root isn't used.
    /// </summary>
    /// <exception cref="ODataException">A client mistake (400), as the service would answer it.</exception>
    public static ODataQuery<T> Parse<T>(IQueryCollection query, ODataServiceOptions? options = null)
        where T : IODataEntity<T>
    {
        ArgumentNullException.ThrowIfNull(query);
        var raw = new List<KeyValuePair<string, string>>(query.Count);
        var length = 0;
        foreach (var (name, values) in query)
        {
            if (values.Count > 1)
            {
                var clean = name.Replace("\0", "", StringComparison.Ordinal);
                throw new ODataException(400, "DuplicateQueryOption", $"Query option '{clean}' appears more than once.", clean);
            }

            var value = values.ToString();

            // The query string, with its '?', as a client that percent-encodes spaces and reserved characters sends it (the
            // service checks the raw one, which a client may have encoded otherwise: '+' for a space, %27 for a quote).
            length += EncodedLength(name) + EncodedLength(value) + 2;
            raw.Add(new(name, value));
        }

        return ODataQuery<T>.Create(raw, length, options);
    }

    /// <summary>The length of a name or value as a client sends it: a character it leaves raw counts one, any other the
    /// three of each UTF-8 byte's %XX.</summary>
    private static int EncodedLength(string text)
    {
        var length = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            length += rune.IsAscii && QueryText.Raw((char)rune.Value) ? 1 : 3 * rune.Utf8SequenceLength;
        }

        return length;
    }

    /// <summary>
    /// Parses a query string as <see cref="Parse{T}(IQueryCollection, ODataServiceOptions?)"/> does: the part of a URL
    /// after its <c>?</c> (<c>$filter=…&amp;$orderby=…</c>), percent-encoded as in a URL, so a <c>+</c> is a space and a
    /// literal plus is <c>%2B</c>. A whole URL (<c>https://host/odata/Orders?$filter=…</c>, or a path with its query) is
    /// accepted too: what precedes its <c>?</c> is ignored.
    /// </summary>
    /// <exception cref="ODataException">A client mistake (400), as the service would answer it.</exception>
    public static ODataQuery<T> Parse<T>(string queryText, ODataServiceOptions? options = null)
        where T : IODataEntity<T>
    {
        ArgumentNullException.ThrowIfNull(queryText);

        // A URL (a scheme) or a path (a leading '/'): what follows a '#' is a fragment, and the query starts after the first
        // '?' before it, which a path can't hold unencoded. Anything else is the query string itself, with or without a
        // leading '?'.
        string query;
        if (queryText.StartsWith('/') || queryText.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || queryText.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            var hash = queryText.IndexOf('#', StringComparison.Ordinal);
            var url = hash < 0 ? queryText : queryText[..hash];
            var question = url.IndexOf('?', StringComparison.Ordinal);
            query = question < 0 ? "" : url[(question + 1)..];
        }
        else
        {
            var hash = queryText.IndexOf('#', StringComparison.Ordinal);
            query = hash < 0 ? queryText : queryText[..hash];
            query = query.StartsWith('?') ? query[1..] : query;
        }

        var parsed = QueryHelpers.ParseQuery("?" + query);
        var raw = new List<KeyValuePair<string, string>>(parsed.Count);
        foreach (var (name, values) in parsed)
        {
            // A path without its leading '/' (odata/Orders?$filter=…) would make "odata/Orders?$filter" a custom option,
            // silently ignored: refuse it.
            if (name.Contains('?', StringComparison.Ordinal))
            {
                throw ODataException.BadRequest("InvalidQueryOption", "The text isn't a query string: pass the part after '?', a path starting with '/', or an absolute URL.");
            }

            if (values.Count > 1)
            {
                var clean = name.Replace("\0", "", StringComparison.Ordinal);
                throw new ODataException(400, "DuplicateQueryOption", $"Query option '{clean}' appears more than once.", clean);
            }

            raw.Add(new(name, values.ToString()));
        }

        // MaxQueryLength as the service applies it: to the query string as sent, encoded, with its '?'.
        return ODataQuery<T>.Create(raw, query.Length == 0 ? 0 : query.Length + 1, options);
    }
}

/// <summary>The characters a client leaves raw in a query string's option names and values (RFC 3986 less the delimiters).</summary>
file static class QueryText
{
    public static bool Raw(char c) => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9')
        or '-' or '.' or '_' or '~' or '!' or '$' or '\'' or '(' or ')' or '*' or ',' or ';' or ':' or '@' or '/' or '?';
}

/// <summary>How <see cref="ODataQuery{T}"/> pages what it reads.</summary>
public enum ODataPaging
{
    /// <summary>
    /// Every matching row (an export of a grid's URL): <c>$top</c>, <c>$skip</c> and <c>$count</c> are ignored and no page
    /// size applies.
    /// </summary>
    None,

    /// <summary><c>$top</c> and <c>$skip</c> as the query gives them, without a server page size.</summary>
    Query,

    /// <summary>As the service: at most <see cref="ODataLimits.PageSize"/> rows, after <c>$skip</c>.</summary>
    Server,
}

/// <summary>How <see cref="ODataQuery{T}.ReadRowsAsync"/> and <see cref="ODataQuery{T}.WriteJsonAsync"/> read.</summary>
public sealed class ODataReadOptions
{
    internal static ODataReadOptions Default { get; } = new();

    /// <summary>The paging; <see cref="ODataPaging.Query"/> unless set.</summary>
    public ODataPaging Paging { get; init; } = ODataPaging.Query;

    /// <summary>
    /// The most rows a read may return; null (the default) for no cap, the caller's choice. A query that would return more
    /// throws an <see cref="ODataException"/> with status 413 when the row past the cap is read: the rows before it have
    /// been returned by then.
    /// </summary>
    public long? MaxRows { get; init; }

    internal void Validate()
    {
        if (Paging is not (ODataPaging.None or ODataPaging.Query or ODataPaging.Server))
        {
            throw new ArgumentOutOfRangeException(nameof(Paging), Paging, "Not an ODataPaging value.");
        }

        if (MaxRows is { } max && (max <= 0 || max >= int.MaxValue))
        {
            throw new ArgumentOutOfRangeException(nameof(MaxRows), max, "MaxRows must be between 1 and 2147483646, or null for no cap.");
        }
    }
}

/// <summary>
/// A parsed, validated OData query over <typeparamref name="T"/> (<see cref="ODataQuery.Parse{T}(string, ODataServiceOptions?)"/>),
/// run over any base query of <typeparamref name="T"/> (<see cref="SqlSource{T}"/>) on its session: the caller owns the
/// connection and the transaction. Nothing constructs <typeparamref name="T"/>: rows are the selected members' values.
/// Immutable; it can run any number of times.
/// </summary>
public sealed class ODataQuery<T>
    where T : IODataEntity<T>
{
    private readonly ODataQueryPlan _plan;
    private readonly ODataMember[] _columns;

    private ODataQuery(ODataQueryPlan plan, ODataMember[] columns)
    {
        _plan = plan;
        _columns = columns;
        Columns = Array.ConvertAll(columns, c => c.Name);
    }

    /// <summary>
    /// The names of the columns <see cref="ReadRowsAsync"/> returns, in the order <c>$select</c> lists them, else in
    /// member order; OData names, as in the service's payloads.
    /// </summary>
    public IReadOnlyList<string> Columns { get; }

    internal ODataQueryPlan Plan => _plan;

    internal static ODataQuery<T> Create(List<KeyValuePair<string, string>> raw, int length, ODataServiceOptions? options)
    {
        options ??= new ODataServiceOptions();
        var limits = options.Limits ?? throw new ArgumentException("The options' Limits are null.", nameof(options));
        limits.Validate();
        var zone = ODataTimeZone.From(options.DateTimeZone ?? throw new ArgumentException("The options' DateTimeZone is null.", nameof(options)), nameof(options));
        if (length > limits.MaxQueryLength)
        {
            throw ODataException.BadRequest("LimitExceeded", $"The query string is longer than {limits.MaxQueryLength.ToString(CultureInfo.InvariantCulture)} characters.");
        }

        var (parsed, aliases) = ODataParser.Collect(raw);
        if (parsed.ContainsKey("expand"))
        {
            throw ODataException.NotSupported("$expand in a query without HTTP", "$expand");
        }

        if (parsed.ContainsKey("apply"))
        {
            throw ODataException.NotSupported("$apply in a query without HTTP", "$apply");
        }

        var plan = ODataParser.Parse(T.EntityType, parsed, aliases, ODataRequestKind.Collection, null, limits, zone);
        if (plan.UsesNavigations)
        {
            throw ODataException.NotSupported("any/all in a query without HTTP (a navigation reads the entity set the service maps for its target)", "$filter");
        }

        return new ODataQuery<T>(plan, Order(plan, parsed.TryGetValue("select", out var select) ? select : null));
    }

    /// <summary>The selected members in the order <c>$select</c> lists them (the parser keeps declaration order).</summary>
    private static ODataMember[] Order(ODataQueryPlan plan, string? select)
    {
        if (select is null || !plan.SelectExplicit)
        {
            return plan.Select;
        }

        var listed = new List<ODataMember>(plan.Select.Length);
        foreach (var part in select.Split(','))
        {
            var name = part.Trim();
            if (name == "*")
            {
                return plan.Select;
            }

            if (plan.Root.Find(name) is { } m && !listed.Contains(m))
            {
                listed.Add(m);
            }
        }

        return [.. listed];
    }

    /// <summary>
    /// The number of rows the filter selects (what <c>@odata.count</c> reports): <c>$top</c> and <c>$skip</c> don't apply.
    /// Opens the source's connection when it is closed, and closes it again.
    /// </summary>
    /// <exception cref="ODataException">400 for a filter the database can't evaluate over the data; 503 for a timeout.</exception>
    public async Task<long> CountAsync(SqlSource<T> source, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        var batch = Compose(source, _plan.WithPaging(null, 0, count: true), take: 0, fetchOneMore: false, cancellationToken);
        var connection = source.Session.Connection;
        // A running statement may be cancelled only on a connection this call opens, outside an ambient transaction: one
        // already open may hold a transaction the session doesn't know of, and a cancellation would abort it (PostgreSQL:
        // 25P02, the commit then saves nothing; SQL Server with XACT_ABORT ON: rolled back). The ambient transaction is
        // read before the open (the provider enlists the connection when the open starts, and a scope that doesn't flow
        // isn't visible after an asynchronous open), and only then (a completed scope throws when read).
        var ambient = connection.State != ConnectionState.Open && System.Transactions.Transaction.Current is not null;
        var opened = await ODataExecution.OpenAsync(source.Dialect, connection, cancellationToken).ConfigureAwait(false);
        try
        {
            var mayCancel = opened && !ambient;
            var provider = mayCancel ? cancellationToken : CancellationToken.None;
            var composed = await ExecuteAsync(source, batch, CommandBehavior.SingleResult | CommandBehavior.SingleRow, provider, cancellationToken).ConfigureAwait(false);
            await using (composed.ConfigureAwait(false))
            {
                await ReadAsync(source, composed.Reader, provider, cancellationToken).ConfigureAwait(false);
                return composed.Reader.GetInt64(0);
            }
        }
        finally
        {
            if (opened)
            {
                await connection.CloseAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// The matching rows, streamed from one reader in <c>$orderby</c> order, then by the key: each <see cref="ODataRow"/>
    /// holds the selected members' values as stored (a DateTime isn't moved to the service's zone) and is valid until the
    /// next row is read. <paramref name="options"/> chooses the paging (<see cref="ODataPaging.None"/> for an export) and a
    /// row cap. Opens the source's connection when it is closed, and closes it when the enumeration ends. Stopping early
    /// cancels the statement only on a connection this call opened outside an ambient transaction; on one that was
    /// already open, which may hold a transaction a cancellation would abort, the token is checked between rows and the
    /// rest is read and dropped.
    /// </summary>
    /// <exception cref="ODataException">
    /// 413 when the rows pass <see cref="ODataReadOptions.MaxRows"/>; 400 for a filter the database can't evaluate over the
    /// data; 503 for a timeout.
    /// </exception>
    public IAsyncEnumerable<ODataRow> ReadRowsAsync(SqlSource<T> source, ODataReadOptions? options = null, CancellationToken cancellationToken = default)
    {
        // Checked when called, not at the first MoveNextAsync.
        ArgumentNullException.ThrowIfNull(source);
        var read = options ?? ODataReadOptions.Default;
        read.Validate();
        return ReadRowsCoreAsync(source, read, cancellationToken);
    }

    private async IAsyncEnumerable<ODataRow> ReadRowsCoreAsync(SqlSource<T> source, ODataReadOptions read, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var (plan, take, fetchOneMore) = Paged(read, count: false);
        var batch = Compose(source, plan, take, fetchOneMore, cancellationToken);
        if (!batch.HasPage)
        {
            yield break;   // $top=0
        }

        var connection = source.Session.Connection;
        // A running statement may be cancelled only on a connection this call opens, outside an ambient transaction: one
        // already open may hold a transaction the session doesn't know of, and a cancellation would abort it (PostgreSQL:
        // 25P02, the commit then saves nothing; SQL Server with XACT_ABORT ON: rolled back). The ambient transaction is
        // read before the open (the provider enlists the connection when the open starts, and a scope that doesn't flow
        // isn't visible after an asynchronous open), and only then (a completed scope throws when read).
        var ambient = connection.State != ConnectionState.Open && System.Transactions.Transaction.Current is not null;
        var opened = await ODataExecution.OpenAsync(source.Dialect, connection, cancellationToken).ConfigureAwait(false);
        try
        {
            var mayCancel = opened && !ambient;
            var provider = mayCancel ? cancellationToken : CancellationToken.None;
            var composed = await ExecuteAsync(source, batch, CommandBehavior.SingleResult, provider, cancellationToken).ConfigureAwait(false);
            var completed = false;
            var faulted = false;
            try
            {
                var reader = composed.Reader;
                var ordinals = new int[_columns.Length];
                for (var i = 0; i < ordinals.Length; i++)
                {
                    ordinals[i] = batch.Page.Ordinals[_columns[i].Index];
                }

                var row = new ODataRow(reader, _columns, ordinals);
                long rows = 0;
                while (true)
                {
                    // The read's own errors (a data error, a timeout, the token, a 413) are told from the caller leaving,
                    // whose drain may meet an error the caller must hear of (see CloseAsync).
                    try
                    {
                        if (!await ReadAsync(source, reader, provider, cancellationToken).ConfigureAwait(false))
                        {
                            break;
                        }

                        // Npgsql checks the token only when it reads from the network, after many buffered rows.
                        cancellationToken.ThrowIfCancellationRequested();
                        if (++rows > take)
                        {
                            // The row past the cap, read to know the cap was passed (fetchOneMore).
                            throw fetchOneMore ? TooManyRows(read.MaxRows!.Value) : new InvalidOperationException("The reader returned more rows than the statement's limit.");
                        }
                    }
                    catch
                    {
                        faulted = true;
                        throw;
                    }

                    yield return row;
                }

                completed = true;
            }
            finally
            {
                await CloseAsync(source, composed, completed, mayCancel, faulted).ConfigureAwait(false);
            }
        }
        finally
        {
            if (opened)
            {
                await connection.CloseAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Disposes the reader. When the caller stopped before the end (a break, an exception, cancellation, a 413) and the
    /// statement may be cancelled, it is cancelled first, or the provider would read every remaining row, and its
    /// cancellation error is dropped. Otherwise the rest is read and dropped here, asynchronously (SqlClient's reader
    /// would drain it synchronously when disposed). An error in it (a data error in a row nobody reads, a broken
    /// connection) is thrown when the caller left (a break, its own exception), since on a connection that may hold a
    /// transaction it means the transaction was aborted (PostgreSQL then commits nothing, without an error): mapped as a
    /// read's (400 for a data error, 503 for a timeout). When the read ended by its own error
    /// (<paramref name="faulted"/>: a 400, 413, 503 or the token), that one stands and the drain's is dropped. A dispose
    /// error after it is dropped.
    /// </summary>
    private static async ValueTask CloseAsync(SqlSource<T> source, ComposedReader composed, bool completed, bool mayCancel, bool faulted)
    {
        if (!completed && !mayCancel)
        {
            DbException? drained = null;
            try
            {
                while (await composed.Reader.ReadAsync(CancellationToken.None).ConfigureAwait(false) || await composed.Reader.NextResultAsync(CancellationToken.None).ConfigureAwait(false))
                {
                }
            }
            catch (DbException e)
            {
                drained = e;
            }
            catch (InvalidOperationException)
            {
                // The reader closed under the drain (a broken connection): its own error, if any, came first.
            }

            try
            {
                await composed.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception e) when (e is DbException or InvalidOperationException)
            {
                // After the drain: nothing more to tell.
            }

            if (drained is not null && !faulted)
            {
                // Mapped as a read's error is: 400 for a data error, 503 for a timeout; another as it was thrown.
                if (source.Dialect.IsDataError(drained))
                {
                    throw ODataExecution.DataError(drained);
                }

                if (source.Dialect.IsTimeout(drained))
                {
                    throw ODataExecution.Timeout(drained);
                }

                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(drained);
            }

            return;
        }

        if (completed)
        {
            await composed.DisposeAsync().ConfigureAwait(false);
            return;
        }

        try
        {
            composed.Cancel();
            await composed.DisposeAsync().ConfigureAwait(false);
        }
        catch (DbException)
        {
            // The cancelled command's error (SqlClient: "Operation cancelled by user"; Npgsql: 57014): nothing to report.
        }
    }

    /// <summary>
    /// Writes the matching rows as the service's JSON writes a collection (<c>{"@odata.count":…,"value":[…]}</c>): each
    /// row's selected members in member order, DateTime values in the service's time zone, <c>@odata.count</c> when
    /// <c>$count=true</c> and the paging isn't <see cref="ODataPaging.None"/>; no <c>@odata.context</c> or
    /// <c>@odata.nextLink</c>, which belong to the service. Rows are streamed into <paramref name="utf8Json"/> as they are
    /// read, so a failure part way leaves it incomplete.
    /// </summary>
    /// <exception cref="ODataException">As <see cref="ReadRowsAsync"/>.</exception>
    public async Task WriteJsonAsync(Stream utf8Json, SqlSource<T> source, ODataReadOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(utf8Json);
        ArgumentNullException.ThrowIfNull(source);
        var read = options ?? ODataReadOptions.Default;
        read.Validate();
        var (plan, take, fetchOneMore) = Paged(read, count: _plan.Count && read.Paging != ODataPaging.None);
        var batch = Compose(source, plan, take, fetchOneMore, cancellationToken);
        await using var w = new Utf8JsonWriter(utf8Json);
        w.WriteStartObject();
        if (batch.Statements.Count == 0)
        {
            // $top=0 without $count: nothing to ask the database.
            w.WriteStartArray(ODataJson.Value);
            w.WriteEndArray();
            w.WriteEndObject();
            await w.FlushAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        var connection = source.Session.Connection;
        // A running statement may be cancelled only on a connection this call opens, outside an ambient transaction: one
        // already open may hold a transaction the session doesn't know of, and a cancellation would abort it (PostgreSQL:
        // 25P02, the commit then saves nothing; SQL Server with XACT_ABORT ON: rolled back). The ambient transaction is
        // read before the open (the provider enlists the connection when the open starts, and a scope that doesn't flow
        // isn't visible after an asynchronous open), and only then (a completed scope throws when read).
        var ambient = connection.State != ConnectionState.Open && System.Transactions.Transaction.Current is not null;
        var opened = await ODataExecution.OpenAsync(source.Dialect, connection, cancellationToken).ConfigureAwait(false);
        try
        {
            var mayCancel = opened && !ambient;
            var provider = mayCancel ? cancellationToken : CancellationToken.None;
            var composed = await ExecuteAsync(source, batch, CommandBehavior.Default, provider, cancellationToken).ConfigureAwait(false);
            var completed = false;
            try
            {
                var reader = composed.Reader;
                if (batch.HasCount)
                {
                    await ReadAsync(source, reader, provider, cancellationToken).ConfigureAwait(false);
                    w.WriteNumber(ODataJson.Count, reader.GetInt64(0));
                    if (batch.HasPage && !await NextResultAsync(source, reader, provider, cancellationToken).ConfigureAwait(false))
                    {
                        throw new InvalidOperationException("Missing result set.");
                    }
                }

                w.WriteStartArray(ODataJson.Value);
                long rows = 0;
                while (batch.HasPage && await ReadAsync(source, reader, provider, cancellationToken).ConfigureAwait(false))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (++rows > take)
                    {
                        throw fetchOneMore ? TooManyRows(read.MaxRows!.Value) : new InvalidOperationException("The reader returned more rows than the statement's limit.");
                    }

                    w.WriteStartObject();
                    ODataJson.WriteSelected<T>(w, reader, batch.Page.Ordinals, _plan.DateTimeZone);
                    w.WriteEndObject();
                    if (w.BytesPending > 16 * 1024)
                    {
                        await w.FlushAsync(cancellationToken).ConfigureAwait(false);
                    }
                }

                w.WriteEndArray();
                w.WriteEndObject();
                await w.FlushAsync(cancellationToken).ConfigureAwait(false);
                completed = true;
            }
            finally
            {
                await CloseAsync(source, composed, completed, mayCancel, faulted: true).ConfigureAwait(false);
            }
        }
        finally
        {
            if (opened)
            {
                await connection.CloseAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// The plan, the rows to read and whether one more is read to detect passing <see cref="ODataReadOptions.MaxRows"/>.
    /// No cap and no <c>$top</c> reads up to int.MaxValue rows (the composer always writes a row limit).
    /// </summary>
    private (ODataQueryPlan Plan, int Take, bool FetchOneMore) Paged(ODataReadOptions read, bool count)
    {
        var plan = read.Paging switch
        {
            ODataPaging.None => _plan.WithPaging(null, 0, count: false),
            _ => _plan.WithPaging(_plan.Top, _plan.Skip, count),
        };
        long limit = read.Paging switch
        {
            ODataPaging.None => int.MaxValue,
            ODataPaging.Query => _plan.Top ?? int.MaxValue,
            _ => Math.Min(_plan.Top ?? int.MaxValue, _plan.Limits.PageSize),
        };
        return read.MaxRows is { } max && max < limit ? (plan, (int)max, true) : (plan, (int)limit, false);
    }

    private static ComposedBatch Compose(SqlSource<T> source, ODataQueryPlan plan, int take, bool fetchOneMore, CancellationToken cancellationToken) =>
        new SqlComposer(plan, source, new NavigationSources(NoNavigation, T.EntityType, NavigationSource.Of(source)))
            .Compose(take, fetchOneMore, describe: false, cancellationToken: cancellationToken);

    /// <summary>any/all reads the entity set mapped for the navigation's target, which only the service knows (refused at Parse).</summary>
    private static NavigationSource NoNavigation(ODataEntityType target) =>
        throw new InvalidOperationException($"A query without HTTP has no source for {target.Name}.");

    private static ODataException TooManyRows(long max) =>
        new(413, "LimitExceeded", $"The query returns more than {max.ToString(CultureInfo.InvariantCulture)} rows (ODataReadOptions.MaxRows).");

    /// <summary>
    /// Runs the batch with <paramref name="provider"/>: the caller's token where the statement may be cancelled, else none
    /// (a token can't then interrupt a running statement; it is checked between rows). The caller's token is checked
    /// first, so a token already cancelled never starts a statement.
    /// </summary>
    private static async Task<ComposedReader> ExecuteAsync(SqlSource<T> source, ComposedBatch batch, CommandBehavior behavior, CancellationToken provider, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            return await source.Dialect.ExecuteReaderAsync(source.Session, batch.Statements, batch.BatchScope, behavior, provider).ConfigureAwait(false);
        }
        catch (DbException e) when (source.Dialect.IsDataError(e))
        {
            throw ODataExecution.DataError(e);
        }
        catch (DbException e) when (!cancellationToken.IsCancellationRequested && source.Dialect.IsTimeout(e))
        {
            throw ODataExecution.Timeout(e);
        }
    }

    /// <summary>The next result set, mapped and checked as <see cref="ReadAsync"/>.</summary>
    private static async ValueTask<bool> NextResultAsync(SqlSource<T> source, DbDataReader reader, CancellationToken provider, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            return await reader.NextResultAsync(provider).ConfigureAwait(false);
        }
        catch (DbException e) when (source.Dialect.IsDataError(e))
        {
            throw ODataExecution.DataError(e);
        }
        catch (DbException e) when (!cancellationToken.IsCancellationRequested && source.Dialect.IsTimeout(e))
        {
            throw ODataExecution.Timeout(e);
        }
    }

    /// <summary>
    /// The next row; a data error or a timeout while reading is mapped as when the command ran. The caller's token is
    /// checked before the read: given a cancelled token, SqlClient cancels the command itself, which a transaction
    /// wouldn't survive.
    /// </summary>
    private static async ValueTask<bool> ReadAsync(SqlSource<T> source, DbDataReader reader, CancellationToken provider, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            return await reader.ReadAsync(provider).ConfigureAwait(false);
        }
        catch (DbException e) when (source.Dialect.IsDataError(e))
        {
            throw ODataExecution.DataError(e);
        }
        catch (DbException e) when (!cancellationToken.IsCancellationRequested && source.Dialect.IsTimeout(e))
        {
            throw ODataExecution.Timeout(e);
        }
    }
}
