using System.Globalization;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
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
/// when the application has started, the host logs it as its startup error and stops with exit code 1; without a host
/// lifetime it is thrown when the endpoints are built.
/// </remarks>
public sealed class ODataServiceBuilder<TSession> : IEndpointConventionBuilder
    where TSession : notnull
{
    private readonly RouteGroupBuilder _group;
    private readonly string _prefix;
    private readonly ODataLimits _limits;
    private readonly Uri? _serviceRoot;
    private readonly List<EntitySet> _sets = [];
    private string? _metadata;

    internal ODataServiceBuilder(IServiceProvider services, RouteGroupBuilder group, string prefix, ODataLimits limits, Uri? serviceRoot)
    {
        _group = group;
        _prefix = prefix;
        _limits = limits;
        _serviceRoot = serviceRoot;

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
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(source);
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

        _sets.Add(new EntitySet(name, type, (session, user) => NavigationSource.Of(source(session, user))));
        _metadata = null;
        _group.MapGet("/" + name, Handle(ODataRequestKind.Collection));
        _group.MapGet("/" + name + "/$count", Handle(ODataRequestKind.Count));
        _group.MapGet("/" + name + "({key})", Handle(ODataRequestKind.Entity));
        return this;

        RequestDelegate Handle(ODataRequestKind kind) => ctx => ODataErrors.RunAsync(ctx, name, async () =>
        {
            var key = kind == ODataRequestKind.Entity ? ctx.Request.RouteValues["key"] as string : null;
            var (plan, request) = Bind<T>(ctx, name, kind, key);
            var session = ctx.RequestServices.GetRequiredService<TSession>();
            var user = ctx.User;
            var composed = new ODataSqlQuery<T>(plan, request, source(session, user), target => Find(target).Source(session, user));
            var logger = ODataErrors.Logger(ctx);
            using var response = await composed.ExecuteAsync(logger.IsEnabled(LogLevel.Debug) ? s => ODataErrors.LogSql(logger, s) : null, ctx.RequestAborted).ConfigureAwait(false);
            await ODataErrors.WriteAsync(ctx, 200, response.ContentType, response.Body, ctx.RequestAborted).ConfigureAwait(false);
        });
    }

    /// <summary>The entity set of a navigation's target: there is one (<see cref="CheckNavigations"/> ran before any request).</summary>
    private EntitySet Find(ODataEntityType type) => _sets.First(s => ReferenceEquals(s.Type, type));

    /// <summary>Every navigation of every mapped type leads to a mapped type (the same view model, not one of the same name).</summary>
    private void CheckNavigations()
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
    private (ODataQueryPlan Plan, ODataRequestInfo Request) Bind<T>(HttpContext ctx, string entitySet, ODataRequestKind kind, string? key)
        where T : IODataEntity<T>
    {
        var request = ctx.Request;
        // MaxQueryLength, checked on the query string as it arrives, before it is parsed.
        if ((request.QueryString.Value?.Length ?? 0) > _limits.MaxQueryLength)
        {
            throw ODataException.BadRequest("LimitExceeded", $"The query string is longer than {_limits.MaxQueryLength.ToString(CultureInfo.InvariantCulture)} characters.");
        }

        var raw = new List<KeyValuePair<string, string>>();
        foreach (var (name, values) in request.Query)
        {
            if (values.Count > 1)
            {
                throw new ODataException(400, "DuplicateQueryOption", $"Query option '{name.Replace("\0", "", StringComparison.Ordinal)}' appears more than once.", name.Replace("\0", "", StringComparison.Ordinal));
            }

            raw.Add(new(name, values.ToString()));
        }

        var pageSize = _limits.PageSize;
        foreach (var prefer in request.Headers["Prefer"])
        {
            foreach (var part in (prefer ?? "").Split(','))
            {
                var p = part.Trim();
                if (p.Length > 18 && System.Text.Ascii.EqualsIgnoreCase(p.AsSpan(0, 18), "odata.maxpagesize=")
                    && int.TryParse(p.AsSpan(18), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0)
                {
                    pageSize = Math.Min(n, _limits.PageSize);
                }
            }
        }

        if (pageSize != _limits.PageSize)
        {
            ctx.Response.Headers["Preference-Applied"] = "odata.maxpagesize=" + pageSize.ToString(CultureInfo.InvariantCulture);
        }

        var root = Root(ctx);
        return (ODataSqlQuery<T>.Parse(raw, kind, key, _limits), new ODataRequestInfo
        {
            ServiceRoot = root,
            EntitySet = entitySet,
            RequestUrl = _serviceRoot is null ? $"{request.PathBase}{request.Path}" : root + "/" + Uri.EscapeDataString(entitySet),
            RawQuery = raw,
            PageSize = pageSize,
        });
    }

    /// <summary>The configured service root, or the path-absolute one; never built from the Host header.</summary>
    private string Root(HttpContext ctx) =>
        _serviceRoot is { } root ? root.AbsoluteUri.TrimEnd('/') : $"{ctx.Request.PathBase}{_prefix}";

    internal Task WriteServiceDocumentAsync(HttpContext ctx)
    {
        var buffer = new PooledBufferWriter(1024);
        ODataMetadata.WriteServiceDocument(buffer, Root(ctx), Sets());
        return WriteAndReturnAsync(ctx, "application/json; odata.metadata=minimal", buffer);
    }

    internal Task WriteMetadataAsync(HttpContext ctx)
    {
        var xml = _metadata ??= ODataMetadata.ComposeCsdl(Sets());
        var buffer = new PooledBufferWriter(Encoding.UTF8.GetMaxByteCount(xml.Length));
        Encoding.UTF8.GetBytes(xml, buffer);
        return WriteAndReturnAsync(ctx, "application/xml", buffer);
    }

    private List<(string Name, ODataEntityType Type)> Sets() => _sets.ConvertAll(s => (s.Name, s.Type));

    private static async Task WriteAndReturnAsync(HttpContext ctx, string contentType, PooledBufferWriter buffer)
    {
        using (buffer)
        {
            await ODataErrors.WriteAsync(ctx, 200, contentType, buffer.WrittenMemory, ctx.RequestAborted).ConfigureAwait(false);
        }
    }

    void IEndpointConventionBuilder.Add(Action<EndpointBuilder> convention) => ((IEndpointConventionBuilder)_group).Add(convention);

    void IEndpointConventionBuilder.Finally(Action<EndpointBuilder> finallyConvention) => ((IEndpointConventionBuilder)_group).Finally(finallyConvention);

    /// <summary>An entity set: its name, its type, and its base query for a request's session and user.</summary>
    private sealed record EntitySet(string Name, ODataEntityType Type, Func<TSession, ClaimsPrincipal, NavigationSource> Source);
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

    /// <summary>
    /// Runs <paramref name="work"/>: an <see cref="ODataException"/> becomes its OData error (a 5xx logged with what the
    /// client isn't told), nothing is written when the client has gone, and any other failure is logged and answered 500.
    /// </summary>
    public static async Task RunAsync(HttpContext ctx, string endpoint, Func<Task> work)
    {
        try
        {
            await work().ConfigureAwait(false);
        }
        catch (ODataException e)
        {
            if (e.Status >= 500)
            {
                _logUnserved(Logger(ctx), endpoint, e.Status, e.Code, (e.InnerException?.Message ?? e.Message).ReplaceLineEndings(" "), null);
            }

            if (e.RetryAfterSeconds is { } seconds && !ctx.Response.HasStarted)
            {
                ctx.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
            }

            await WriteErrorAsync(ctx, e.Status, e.Code, e.Message, e.Target).ConfigureAwait(false);
        }
        catch (Exception) when (ctx.RequestAborted.IsCancellationRequested)
        {
            // The client went away; there is nobody to answer.
        }
        catch (Exception e) when (!ctx.Response.HasStarted)
        {
            // Anything else is the server's failure: logged, and answered with an OData error rather than a dropped connection.
            _logFailure(Logger(ctx), endpoint, e);
            await WriteErrorAsync(ctx, StatusCodes.Status500InternalServerError, "ServerError", "The request failed on the server.", null).ConfigureAwait(false);
        }
    }

    public static ILogger Logger(HttpContext ctx) =>
        ctx.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("OpenAutoMapper.OData") ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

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
        await WriteAsync(ctx, status, ODataJson.ErrorContentType, buffer.WrittenMemory, ctx.RequestAborted).ConfigureAwait(false);
    }
}
