using System.Globalization;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenAutoMapper.OData.Json;
using OpenAutoMapper.OData.Language;
using OpenAutoMapper.Sql.Composition;

namespace OpenAutoMapper.OData;

/// <summary>
/// An OData service under a route prefix (<c>app.MapODataService("/odata")</c>): the service document, <c>$metadata</c>
/// and the entity sets mapped on it. Endpoint conventions (<c>RequireAuthorization</c>, …) apply to all of them.
/// </summary>
public sealed class ODataServiceBuilder : IEndpointConventionBuilder
{
    private static readonly Action<ILogger, string, Exception?> _logFailure =
        LoggerMessage.Define<string>(LogLevel.Error, new EventId(1, "ODataFailure"), "OData request for {EntitySet} failed.");

    private static readonly Action<ILogger, string, string, Exception?> _logSql =
        LoggerMessage.Define<string, string>(LogLevel.Debug, new EventId(2, "ODataSql"), "OData SQL: {Sql} -- {Parameters}");

    // One line, no stack trace: a timeout (503) or a request the endpoint can't compose (501), with what the client
    // isn't told (the driver's message, the base queries' names).
    private static readonly Action<ILogger, string, int, string, string, Exception?> _logUnserved =
        LoggerMessage.Define<string, int, string, string>(LogLevel.Warning, new EventId(3, "ODataUnserved"), "OData request for {EntitySet} answered {Status} {Code}: {Detail}");

    private readonly RouteGroupBuilder _group;
    private readonly string _prefix;
    private readonly List<(string Name, ODataEntityType Type)> _sets = [];
    private string? _metadata;
    private Uri? _serviceRoot;

    internal ODataServiceBuilder(RouteGroupBuilder group, string prefix)
    {
        _group = group;
        _prefix = prefix;
    }

    /// <summary>Limits of the entity sets mapped after this is set (ADR 0004 D8 defaults).</summary>
    public ODataLimits Limits { get; set; } = ODataLimits.Default;

    /// <summary>
    /// The service's public absolute URL (<c>https://api.example.com/odata</c>), for <c>@odata.context</c>,
    /// <c>@odata.nextLink</c> and the service document. When null (the default) those URLs are path-absolute
    /// (<c>/odata/$metadata#Orders</c>), which OData's JSON format allows (relative URLs resolve against the request
    /// URL): the request's Host header, which the client chooses, never reaches the payload. Set it for clients that
    /// need absolute URLs, or when a proxy serves the service under another path.
    /// </summary>
    public Uri? ServiceRoot
    {
        get => _serviceRoot;
        set
        {
            if (value is not null && (!value.IsAbsoluteUri || (value.Scheme != Uri.UriSchemeHttps && value.Scheme != Uri.UriSchemeHttp)
                || value.Query.Length > 0 || value.Fragment.Length > 0))
            {
                throw new ArgumentException("The service root must be an absolute http or https URL without a query or fragment.", nameof(value));
            }

            _serviceRoot = value;
        }
    }

    /// <summary>
    /// Maps <c>/{name}</c>, <c>/{name}/$count</c> and <c>/{name}({key})</c> and lists the set in the service document and
    /// <c>$metadata</c>. The handler composes the validated request around a base query, e.g.
    /// <c>(q, session, user) => q.ApplyTo(OrderData.Orders(session, user.TenantId()))</c>; the session is resolved from
    /// the request's services.
    /// </summary>
    public ODataServiceBuilder MapEntitySet<T, TSession>(string name, Func<ODataQuery<T>, TSession, ClaimsPrincipal, ODataSqlQuery<T>> handler)
        where T : IODataEntity<T>
        where TSession : notnull
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(handler);
        if (_sets.Exists(s => s.Name == name))
        {
            throw new InvalidOperationException($"Entity set '{name}' is mapped twice.");
        }

        _sets.Add((name, T.EntityType));
        _metadata = null;
        var limits = Limits;
        _group.MapGet("/" + name, Handle(ODataRequestKind.Collection));
        _group.MapGet("/" + name + "/$count", Handle(ODataRequestKind.Count));
        _group.MapGet("/" + name + "({key})", Handle(ODataRequestKind.Entity));
        return this;

        RequestDelegate Handle(ODataRequestKind kind) => async ctx =>
        {
            var ct = ctx.RequestAborted;
            ODataResponse? response = null;
            try
            {
                var key = kind == ODataRequestKind.Entity ? ctx.Request.RouteValues["key"] as string : null;
                var query = Bind<T>(ctx, name, kind, key, limits);
                var composed = handler(query, ctx.RequestServices.GetRequiredService<TSession>(), ctx.User);
                var logger = Logger(ctx);
                response = await composed.ExecuteAsync(logger.IsEnabled(LogLevel.Debug) ? s => LogSql(logger, s) : null, ct).ConfigureAwait(false);
                await WriteAsync(ctx, response.Status, response.ContentType, response.Body, ct).ConfigureAwait(false);
            }
            catch (ODataException e)
            {
                if (e.Status >= 500)
                {
                    _logUnserved(Logger(ctx), name, e.Status, e.Code, (e.InnerException?.Message ?? e.Message).ReplaceLineEndings(" "), null);
                }

                await WriteErrorAsync(ctx, e.Status, e.Code, e.Message, e.Target).ConfigureAwait(false);
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                // The client went away; there is nobody to answer.
            }
            catch (Exception e) when (!ctx.Response.HasStarted)
            {
                // Anything else is the server's failure: logged, and answered with an OData error rather than a dropped connection.
                _logFailure(Logger(ctx), name, e);
                await WriteErrorAsync(ctx, StatusCodes.Status500InternalServerError, "ServerError", "The request failed on the server.", null).ConfigureAwait(false);
            }
            finally
            {
                response?.Dispose();
            }
        };
    }

    /// <summary>Reads and validates the request; every client mistake is an <see cref="ODataException"/> (400).</summary>
    private ODataQuery<T> Bind<T>(HttpContext ctx, string entitySet, ODataRequestKind kind, string? key, ODataLimits limits)
        where T : IODataEntity<T>
    {
        var request = ctx.Request;
        if (request.QueryString.Value is { Length: > 0 } qs && qs.Length > limits.MaxQueryLength)
        {
            throw new ODataException(400, "LimitExceeded", $"The query string is longer than {limits.MaxQueryLength.ToString(CultureInfo.InvariantCulture)} characters.");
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

        var pageSize = limits.PageSize;
        foreach (var prefer in request.Headers["Prefer"])
        {
            foreach (var part in (prefer ?? "").Split(','))
            {
                var p = part.Trim();
                if (p.Length > 18 && System.Text.Ascii.EqualsIgnoreCase(p.AsSpan(0, 18), "odata.maxpagesize=")
                    && int.TryParse(p.AsSpan(18), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0)
                {
                    pageSize = Math.Min(n, limits.PageSize);
                }
            }
        }

        if (pageSize != limits.PageSize)
        {
            ctx.Response.Headers["Preference-Applied"] = "odata.maxpagesize=" + pageSize.ToString(CultureInfo.InvariantCulture);
        }

        var root = Root(ctx);
        return ODataQuery<T>.Create(raw, kind, key, limits, new ODataRequestInfo
        {
            ServiceRoot = root,
            EntitySet = entitySet,
            RequestUrl = _serviceRoot is null ? $"{request.PathBase}{request.Path}" : root + "/" + Uri.EscapeDataString(entitySet),
            RawQuery = raw,
            PageSize = pageSize,
        });
    }

    /// <summary>The configured <see cref="ServiceRoot"/>, or the path-absolute one; never built from the Host header.</summary>
    private string Root(HttpContext ctx) =>
        _serviceRoot is { } root ? root.AbsoluteUri.TrimEnd('/') : $"{ctx.Request.PathBase}{_prefix}";

    private static ILogger Logger(HttpContext ctx) =>
        ctx.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("OpenAutoMapper.OData") ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

    private static void LogSql(ILogger logger, IReadOnlyList<ComposedStatement> statements)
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

    private static async Task WriteAsync(HttpContext ctx, int status, string contentType, ReadOnlyMemory<byte> body, CancellationToken ct)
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

    internal Task WriteServiceDocumentAsync(HttpContext ctx)
    {
        var buffer = new PooledBufferWriter(1024);
        ODataMetadata.WriteServiceDocument(buffer, Root(ctx), _sets);
        return WriteAndReturnAsync(ctx, "application/json; odata.metadata=minimal", buffer);
    }

    internal Task WriteMetadataAsync(HttpContext ctx)
    {
        var xml = _metadata ??= ODataMetadata.ComposeCsdl(_sets);
        var buffer = new PooledBufferWriter(Encoding.UTF8.GetMaxByteCount(xml.Length));
        Encoding.UTF8.GetBytes(xml, buffer);
        return WriteAndReturnAsync(ctx, "application/xml", buffer);
    }

    private static async Task WriteAndReturnAsync(HttpContext ctx, string contentType, PooledBufferWriter buffer)
    {
        using (buffer)
        {
            await WriteAsync(ctx, 200, contentType, buffer.WrittenMemory, ctx.RequestAborted).ConfigureAwait(false);
        }
    }

    void IEndpointConventionBuilder.Add(Action<EndpointBuilder> convention) => ((IEndpointConventionBuilder)_group).Add(convention);

    void IEndpointConventionBuilder.Finally(Action<EndpointBuilder> finallyConvention) => ((IEndpointConventionBuilder)_group).Finally(finallyConvention);
}
