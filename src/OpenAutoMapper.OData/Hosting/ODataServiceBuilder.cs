using System.Globalization;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OpenAutoMapper.OData.Composition;
using OpenAutoMapper.OData.Json;
using OpenAutoMapper.OData.Language;
using OpenAutoMapper.Sql;

namespace OpenAutoMapper.OData;

/// <summary>
/// An OData service under a route prefix (<c>app.MapODataService&lt;PostgresSession&gt;("/odata")</c>): the service
/// document, <c>$metadata</c> and the entity sets mapped on it, all read through one <typeparamref name="TSession"/> per
/// request. Endpoint conventions (<c>RequireAuthorization</c>, …) apply to all of them.
/// </summary>
/// <remarks>
/// Each view model type is mapped by one entity set of the service, and a navigation reads the entity set mapped for its
/// target type. A navigation whose target no entity set maps is an error, unless the navigation is <c>[ODataIgnore]</c>:
/// with the configure-callback overload of <c>MapODataService</c> it throws synchronously during setup; otherwise, when
/// the application has started, the host logs it as its startup error and stops with exit code 1 (or throws when the
/// endpoints are built without a host lifetime).
/// </remarks>
public sealed class ODataServiceBuilder<TSession> : IEndpointConventionBuilder
    where TSession : notnull
{
    private readonly RouteGroupBuilder _group;
    private readonly string _prefix;
    private readonly ODataLimits _limits;
    private readonly ODataTimeZone? _zone;
    private readonly string? _serviceRootNormalized;
    private readonly ILogger _logger;
    private readonly List<EntitySet> _sets = [];
    private byte[]? _metadataUtf8;
    private byte[]? _serviceDocUtf8;

    internal ODataServiceBuilder(IServiceProvider services, RouteGroupBuilder group, string prefix, ODataLimits limits, Uri? serviceRoot, ODataTimeZone? zone, bool deferValidation = true)
    {
        _group = group;
        _prefix = prefix;
        _limits = limits;
        _zone = zone;
        _serviceRootNormalized = serviceRoot?.AbsoluteUri.TrimEnd('/');
        _logger = services.GetService<ILoggerFactory>()?.CreateLogger("OpenAutoMapper.OData") ?? NullLogger.Instance;

        if (deferValidation)
        {
            // Once every set is mapped: when the application has started, failing fast (the host logs the error as its startup
            // error, then stops with a non-zero exit code rather than answer every request 500), and when the endpoints are
            // built (a host that never starts).
            if (services.GetService<IHostApplicationLifetime>() is { ApplicationStarted.IsCancellationRequested: false } lifetime)
            {
                lifetime.ApplicationStarted.Register(() =>
                {
                    try
                    {
                        CheckNavigations();
                    }
                    catch (InvalidOperationException)
                    {
                        Environment.ExitCode = 1;
                        lifetime.StopApplication();
                        throw;
                    }
                });
            }

            ((IEndpointConventionBuilder)_group).Finally(_ => CheckNavigations());
        }
    }

    /// <summary>
    /// Maps <c>/{name}</c>, <c>/{name}/$count</c> and <c>/{name}({key})</c> for a public (user-independent) entity set
    /// and lists the set in the service document and <c>$metadata</c>.
    /// </summary>
    /// <exception cref="InvalidOperationException">The name, or the type <typeparamref name="T"/>, is mapped already.</exception>
    public ODataServiceBuilder<TSession> MapEntitySet<T>(string name, Func<TSession, SqlSource<T>> source)
        where T : IODataEntity<T>
    {
        ArgumentNullException.ThrowIfNull(source);
        return MapEntitySetCore(name, (session, _) => source(session));
    }

    /// <summary>
    /// Maps <c>/{name}</c>, <c>/{name}/$count</c> and <c>/{name}({key})</c> and lists the set in the service document
    /// and <c>$metadata</c>. <paramref name="source"/> gives the base query for the request's session (from the request's
    /// services) and user, e.g. <c>(session, user) => OrderData.Orders(session, user.TenantId())</c>. It is also what
    /// <c>$expand</c> and <c>any</c>/<c>all</c> read when a navigation leads to <typeparamref name="T"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">The name, or the type <typeparamref name="T"/>, is mapped already.</exception>
    public ODataServiceBuilder<TSession> MapEntitySet<T>(string name, Func<TSession, ClaimsPrincipal, SqlSource<T>> source)
        where T : IODataEntity<T>
    {
        ArgumentNullException.ThrowIfNull(source);
        return MapEntitySetCore(name, (session, ctx) => source(session, ctx.User));
    }

    /// <summary>
    /// Maps <c>/{name}</c>, <c>/{name}/$count</c> and <c>/{name}({key})</c> with access to the full <see cref="HttpContext"/>
    /// (for scoped services, route values or headers alongside <see cref="HttpContext.User"/>).
    /// </summary>
    /// <exception cref="InvalidOperationException">The name, or the type <typeparamref name="T"/>, is mapped already.</exception>
    public ODataServiceBuilder<TSession> MapEntitySet<T>(string name, Func<TSession, ClaimsPrincipal, HttpContext, SqlSource<T>> source)
        where T : IODataEntity<T>
    {
        ArgumentNullException.ThrowIfNull(source);
        return MapEntitySetCore(name, (session, ctx) => source(session, ctx.User, ctx));
    }

    /// <summary>
    /// As <see cref="MapEntitySet{T}(string, Func{TSession, SqlSource{T}})"/>, with options (a page hook,
    /// <see cref="ODataEntitySetOptions.OnPageWritten"/>).
    /// </summary>
    /// <exception cref="InvalidOperationException">The name, or the type <typeparamref name="T"/>, is mapped already.</exception>
    public ODataServiceBuilder<TSession> MapEntitySet<T>(string name, Func<TSession, SqlSource<T>> source, ODataEntitySetOptions options)
        where T : IODataEntity<T>
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(options);
        return MapEntitySetCore(name, (session, _) => source(session), options);
    }

    /// <summary>
    /// As <see cref="MapEntitySet{T}(string, Func{TSession, ClaimsPrincipal, SqlSource{T}})"/>, with options (a page hook,
    /// <see cref="ODataEntitySetOptions.OnPageWritten"/>).
    /// </summary>
    /// <exception cref="InvalidOperationException">The name, or the type <typeparamref name="T"/>, is mapped already.</exception>
    public ODataServiceBuilder<TSession> MapEntitySet<T>(string name, Func<TSession, ClaimsPrincipal, SqlSource<T>> source, ODataEntitySetOptions options)
        where T : IODataEntity<T>
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(options);
        return MapEntitySetCore(name, (session, ctx) => source(session, ctx.User), options);
    }

    /// <summary>
    /// As <see cref="MapEntitySet{T}(string, Func{TSession, ClaimsPrincipal, HttpContext, SqlSource{T}})"/>, with options
    /// (a page hook, <see cref="ODataEntitySetOptions.OnPageWritten"/>).
    /// </summary>
    /// <exception cref="InvalidOperationException">The name, or the type <typeparamref name="T"/>, is mapped already.</exception>
    public ODataServiceBuilder<TSession> MapEntitySet<T>(string name, Func<TSession, ClaimsPrincipal, HttpContext, SqlSource<T>> source, ODataEntitySetOptions options)
        where T : IODataEntity<T>
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(options);
        return MapEntitySetCore(name, (session, ctx) => source(session, ctx.User, ctx), options);
    }

    private ODataServiceBuilder<TSession> MapEntitySetCore<T>(string name, Func<TSession, HttpContext, SqlSource<T>> source, ODataEntitySetOptions? options = null)
        where T : IODataEntity<T>
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        var type = T.EntityType;
        if (_sets.Find(s => s.Name == name || ReferenceEquals(s.Type, type)) is { } mapped)
        {
            throw new InvalidOperationException(mapped.Name == name
                ? $"Entity set '{name}' is mapped twice on the OData service at '{_prefix}'."
                : $"{type.FullName} is mapped twice on the OData service at '{_prefix}', by entity sets '{mapped.Name}' and '{name}'. "
                    + $"Navigations to {type.Name} read the one entity set mapped for it: map each view model once (for another view of the same rows, declare another view model).");
        }

        // Types are told apart by their CLR identity (each view model has one member table); $metadata by their OData name.
        if (_sets.Find(s => s.Type.FullName == type.FullName) is { } sameName)
        {
            throw new InvalidOperationException($"Entity sets '{sameName.Name}' and '{name}' of the OData service at '{_prefix}' map two view models with the same OData name, {type.FullName}. "
                + "Rename one, or move it to another namespace (OMODATA010 reports this within one project).");
        }

        var defaultRoot = _serviceRootNormalized ?? _prefix;
        var escapedName = Uri.EscapeDataString(name);
        var defaultCollectionContext = JsonEncodedText.Encode(defaultRoot + "/$metadata#" + name);
        var defaultEntityContext = JsonEncodedText.Encode(defaultRoot + "/$metadata#" + name + "/$entity");
        var defaultRequestUrl = defaultRoot + "/" + escapedName;
        var onPageWritten = options?.OnPageWritten;

        _sets.Add(new EntitySet(name, type, (session, ctx) => NavigationSource.Of(source(session, ctx))));
        _metadataUtf8 = null;
        _serviceDocUtf8 = null;
        _group.MapGet("/" + name, Handle(ODataRequestKind.Collection));
        _group.MapGet("/" + name + "/$count", Handle(ODataRequestKind.Count));
        _group.MapGet("/" + name + "({key})", Handle(ODataRequestKind.Entity));
        return this;

        RequestDelegate Handle(ODataRequestKind kind) => ctx => ExecuteEndpointAsync(ctx, name, escapedName, defaultCollectionContext, defaultEntityContext, defaultRequestUrl, kind, source, onPageWritten);
    }

    private async Task ExecuteEndpointAsync<T>(
        HttpContext ctx,
        string name,
        string escapedName,
        JsonEncodedText defaultCollectionContext,
        JsonEncodedText defaultEntityContext,
        string defaultRequestUrl,
        ODataRequestKind kind,
        Func<TSession, HttpContext, SqlSource<T>> source,
        Func<ODataPageContext, CancellationToken, ValueTask>? onPageWritten)
        where T : IODataEntity<T>
    {
        try
        {
            var key = kind == ODataRequestKind.Entity ? ctx.Request.RouteValues["key"] as string : null;
            var (plan, request) = Bind<T>(ctx, name, escapedName, defaultCollectionContext, defaultEntityContext, defaultRequestUrl, kind, key);
            var session = ctx.RequestServices.GetRequiredService<TSession>();
            var composed = new ODataSqlQuery<T>(plan, request, source(session, ctx), target => Find(target).Source(session, ctx));
            var logSql = _logger.IsEnabled(LogLevel.Debug) ? (Action<IReadOnlyList<Sql.Composition.ComposedStatement>>)(s => ODataErrors.LogSql(_logger, s)) : null;
            using var response = await composed.ExecuteAsync(logSql, readKeys: onPageWritten is not null, ctx.RequestAborted).ConfigureAwait(false);
            if (onPageWritten is not null && response.Keys is { } keys)
            {
                await NotifyAsync(ctx, name, keys, onPageWritten).ConfigureAwait(false);
            }

            await ODataErrors.WriteResponseAsync(ctx, response, ctx.RequestAborted).ConfigureAwait(false);
        }
        catch (ODataException e)
        {
            await ODataErrors.HandleODataExceptionAsync(ctx, _logger, name, e).ConfigureAwait(false);
        }
        catch (Exception) when (ctx.RequestAborted.IsCancellationRequested)
        {
            // The client went away; there is nobody to answer.
        }
        catch (Exception e) when (!ctx.Response.HasStarted)
        {
            await ODataErrors.HandleUnexpectedExceptionAsync(ctx, _logger, name, e).ConfigureAwait(false);
        }
    }

    /// <summary>The page hook, after the body is complete and before it is sent; what it throws is logged and dropped.</summary>
    private async Task NotifyAsync(HttpContext ctx, string name, IReadOnlyList<ODataKey> keys, Func<ODataPageContext, CancellationToken, ValueTask> onPageWritten)
    {
        try
        {
            await onPageWritten(new ODataPageContext(ctx, name, keys), ctx.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ctx.RequestAborted.IsCancellationRequested)
        {
            // A failure is logged even once the client has gone (an audit write that failed must leave a trace); only the
            // cancellation of an aborted request isn't.
            ODataErrors.LogPageHookFailure(_logger, name, e);
        }
    }

    /// <summary>The entity set of a navigation's target: there is one (<see cref="CheckNavigations"/> ran before any request).</summary>
    private EntitySet Find(ODataEntityType type)
    {
        for (var i = 0; i < _sets.Count; i++)
        {
            if (ReferenceEquals(_sets[i].Type, type))
            {
                return _sets[i];
            }
        }

        throw new InvalidOperationException($"No entity set maps {type.FullName}.");
    }

    /// <summary>Every navigation of every mapped type leads to a mapped type (the same view model, not one of the same name).</summary>
    internal void CheckNavigations()
    {
        foreach (var set in _sets)
        {
            foreach (var navigation in set.Type.Navigations)
            {
                var target = navigation.Target;
                if (!_sets.Exists(s => ReferenceEquals(s.Type, target)))
                {
                    throw new InvalidOperationException($"Navigation '{set.Type.Name}.{navigation.Name}' leads to {target.FullName}. "
                        + $"No entity set of the OData service at '{_prefix}' maps {target.Name}; map one, or mark the navigation [ODataIgnore].");
                }
            }
        }
    }

    /// <summary>Reads and validates the request; every client mistake is an <see cref="ODataException"/> (400).</summary>
    private (ODataQueryPlan Plan, ODataRequestInfo Request) Bind<T>(
        HttpContext ctx,
        string entitySet,
        string escapedEntitySet,
        JsonEncodedText defaultCollectionContext,
        JsonEncodedText defaultEntityContext,
        string defaultRequestUrl,
        ODataRequestKind kind,
        string? key)
        where T : IODataEntity<T>
    {
        var request = ctx.Request;
        // MaxQueryLength, checked on the query string as it arrives, before it is parsed.
        if ((request.QueryString.Value?.Length ?? 0) > _limits.MaxQueryLength)
        {
            throw ODataException.BadRequest("LimitExceeded", $"The query string is longer than {_limits.MaxQueryLength.ToString(CultureInfo.InvariantCulture)} characters.");
        }

        IReadOnlyList<KeyValuePair<string, string>> raw;
        if (!request.QueryString.HasValue)
        {
            raw = Array.Empty<KeyValuePair<string, string>>();
        }
        else
        {
            var list = new List<KeyValuePair<string, string>>(request.Query.Count);
            foreach (var (name, values) in request.Query)
            {
                if (values.Count > 1)
                {
                    var clean = name.Replace("\0", "", StringComparison.Ordinal);
                    throw new ODataException(400, "DuplicateQueryOption", $"Query option '{clean}' appears more than once.", clean);
                }

                list.Add(new(name, values.ToString()));
            }

            raw = list;
        }

        var pageSize = _limits.PageSize;
        var maxPageSizeRequested = false;
        if (request.Headers.TryGetValue("Prefer", out var preferValues))
        {
            foreach (var prefer in preferValues)
            {
                foreach (var part in (prefer ?? "").Split(','))
                {
                    var p = part.Trim();
                    if (p.Length > 18 && Ascii.EqualsIgnoreCase(p.AsSpan(0, 18), "odata.maxpagesize=")
                        && int.TryParse(p.AsSpan(18), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0)
                    {
                        pageSize = Math.Min(n, _limits.PageSize);
                        maxPageSizeRequested = true;
                    }
                }
            }
        }

        if (maxPageSizeRequested)
        {
            ctx.Response.Headers["Preference-Applied"] = "odata.maxpagesize=" + pageSize.ToString(CultureInfo.InvariantCulture);
        }

        var hasCustomPathBase = _serviceRootNormalized is null && request.PathBase.HasValue && request.PathBase.Value != "/";
        var root = Root(ctx);
        return (ODataSqlQuery<T>.Parse(raw, kind, key, _limits, _zone), new ODataRequestInfo
        {
            ServiceRoot = root,
            EntitySet = entitySet,
            RequestUrl = hasCustomPathBase ? root + "/" + escapedEntitySet : defaultRequestUrl,
            RawQuery = raw,
            PageSize = pageSize,
            DefaultCollectionContext = hasCustomPathBase ? null : defaultCollectionContext,
            DefaultEntityContext = hasCustomPathBase ? null : defaultEntityContext,
        });
    }

    /// <summary>The configured service root, or the path-absolute one; never built from the Host header or protocol-relative '//'.</summary>
    private string Root(HttpContext ctx)
    {
        if (_serviceRootNormalized is { } root)
        {
            return root;
        }

        var pathBase = ctx.Request.PathBase.Value;
        if (string.IsNullOrEmpty(pathBase) || pathBase == "/")
        {
            return _prefix;
        }

        return pathBase.TrimEnd('/') + _prefix;
    }

    internal Task WriteServiceDocumentAsync(HttpContext ctx)
    {
        var hasCustomPathBase = _serviceRootNormalized is null && ctx.Request.PathBase.HasValue && ctx.Request.PathBase.Value != "/";
        if (!hasCustomPathBase)
        {
            var bytes = _serviceDocUtf8;
            if (bytes is null)
            {
                using var buffer = new PooledBufferWriter(1024);
                ODataMetadata.WriteServiceDocument(buffer, _serviceRootNormalized ?? _prefix, Sets());
                bytes = _serviceDocUtf8 = buffer.WrittenMemory.ToArray();
            }

            return ODataErrors.WriteAsync(ctx, 200, "application/json; odata.metadata=minimal", bytes, ctx.RequestAborted);
        }

        var dynamicBuffer = new PooledBufferWriter(1024);
        ODataMetadata.WriteServiceDocument(dynamicBuffer, Root(ctx), Sets());
        return WriteAndReturnAsync(ctx, "application/json; odata.metadata=minimal", dynamicBuffer);
    }

    internal Task WriteMetadataAsync(HttpContext ctx)
    {
        var bytes = _metadataUtf8 ??= Encoding.UTF8.GetBytes(ODataMetadata.ComposeCsdl(Sets()));
        return ODataErrors.WriteAsync(ctx, 200, "application/xml", bytes, ctx.RequestAborted);
    }

    private List<(string Name, ODataEntityType Type)> Sets() => _sets.ConvertAll(s => (s.Name, s.Type));

    private static async Task WriteAndReturnAsync(HttpContext ctx, string contentType, PooledBufferWriter buffer)
    {
        using (buffer)
        {
            var response = ctx.Response;
            response.StatusCode = 200;
            response.ContentType = contentType;
            response.Headers["OData-Version"] = "4.0";
            response.ContentLength = buffer.TotalBytes;
            await buffer.WriteToAsync(response.Body, ctx.RequestAborted).ConfigureAwait(false);
        }
    }

    void IEndpointConventionBuilder.Add(Action<EndpointBuilder> convention) => ((IEndpointConventionBuilder)_group).Add(convention);

    void IEndpointConventionBuilder.Finally(Action<EndpointBuilder> finallyConvention) => ((IEndpointConventionBuilder)_group).Finally(finallyConvention);

    /// <summary>An entity set: its name, its type, and its base query for a request's session and HttpContext.</summary>
    private sealed record EntitySet(string Name, ODataEntityType Type, Func<TSession, HttpContext, NavigationSource> Source);
}

/// <summary>The error handling and response writing every OData endpoint shares.</summary>
internal static class ODataErrors
{
    private static readonly Action<ILogger, string, Exception?> _logFailure =
        LoggerMessage.Define<string>(LogLevel.Error, new EventId(1, "ODataFailure"), "OData request for {EntitySet} failed.");

    private static readonly Action<ILogger, string, string, Exception?> _logSql =
        LoggerMessage.Define<string, string>(LogLevel.Debug, new EventId(2, "ODataSql"), "OData SQL: {Sql} -- {Parameters}");

    // One line, no stack trace: a 5xx ODataException such as a timeout (503), with what the client
    // isn't told (the driver's message, the base queries' names).
    private static readonly Action<ILogger, string, int, string, string, Exception?> _logUnserved =
        LoggerMessage.Define<string, int, string, string>(LogLevel.Warning, new EventId(3, "ODataUnserved"), "OData request for {EntitySet} answered {Status} {Code}: {Detail}");

    private static readonly Action<ILogger, string, Exception?> _logPageHook =
        LoggerMessage.Define<string>(LogLevel.Error, new EventId(4, "ODataPageHookFailure"), "The page hook of {EntitySet} failed; the response is sent as it was.");

    public static void LogPageHookFailure(ILogger logger, string entitySet, Exception e) => _logPageHook(logger, entitySet, e);

    public static Task HandleODataExceptionAsync(HttpContext ctx, ILogger logger, string endpoint, ODataException e)
    {
        if (e.Status >= 500)
        {
            _logUnserved(logger, endpoint, e.Status, e.Code, (e.InnerException?.Message ?? e.Message).ReplaceLineEndings(" "), null);
        }

        if (e.RetryAfterSeconds is { } seconds && !ctx.Response.HasStarted)
        {
            ctx.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
        }

        return WriteErrorAsync(ctx, e.Status, e.Code, e.Message, e.Target);
    }

    public static Task HandleUnexpectedExceptionAsync(HttpContext ctx, ILogger logger, string endpoint, Exception e)
    {
        _logFailure(logger, endpoint, e);
        return WriteErrorAsync(ctx, StatusCodes.Status500InternalServerError, "ServerError", "The request failed on the server.", null);
    }

    public static void LogSql(ILogger logger, IReadOnlyList<Sql.Composition.ComposedStatement> statements)
    {
        foreach (var s in statements)
        {
            var parameters = new StringBuilder();
            foreach (var (placeholder, p) in s.Scope.Describe())
            {
                parameters.Append(parameters.Length > 0 ? ", " : "").Append(placeholder).Append('=')
                    .Append(p.IsBaseParameter ? "(base parameter " + p.Name + ")" : p.Value.ToString())
                    .Append(p.StoreType is null ? "" : " (" + p.StoreType + ")");
            }

            _logSql(logger, s.Sql.Replace('\n', ' '), parameters.ToString(), null);
        }
    }

    public static async Task WriteResponseAsync(HttpContext ctx, ODataResponse body, CancellationToken ct)
    {
        var response = ctx.Response;
        response.StatusCode = 200;
        response.ContentType = body.ContentType;
        response.Headers["OData-Version"] = "4.0";
        response.ContentLength = body.ContentLength;
        await body.WriteToAsync(response.Body, ct).ConfigureAwait(false);
    }

    public static async Task WriteAsync(HttpContext ctx, int status, string contentType, ReadOnlyMemory<byte> body, CancellationToken ct)
    {
        var response = ctx.Response;
        response.StatusCode = status;
        response.ContentType = contentType;
        response.Headers["OData-Version"] = "4.0";
        response.ContentLength = body.Length;
        await response.Body.WriteAsync(body, ct).ConfigureAwait(false);
    }

    private static async Task WriteErrorAsync(HttpContext ctx, int status, string code, string message, string? target)
    {
        if (ctx.Response.HasStarted)
        {
            return;
        }

        using var buffer = new PooledBufferWriter(1024);
        ODataJson.WriteError(buffer, code, message, target);
        var response = ctx.Response;
        response.StatusCode = status;
        response.ContentType = ODataJson.ErrorContentType;
        response.Headers["OData-Version"] = "4.0";
        response.ContentLength = buffer.TotalBytes;
        await buffer.WriteToAsync(response.Body, ctx.RequestAborted).ConfigureAwait(false);
    }
}
