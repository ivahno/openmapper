using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using OpenAutoMapper.OData;

namespace Microsoft.AspNetCore.Builder;

/// <summary>Maps an OData service (ADR 0004 D5) on minimal APIs.</summary>
public static class ODataEndpointRouteBuilderExtensions
{
    /// <summary>
    /// Maps the service document (<c>{prefix}</c>) and <c>{prefix}/$metadata</c>; map entity sets on the result with
    /// <see cref="ODataServiceBuilder{TSession}.MapEntitySet{T}"/>. Each request resolves one <typeparamref name="TSession"/>
    /// from its services, and every base query of the request (the entity set's, and those its navigations read) uses it.
    /// </summary>
    /// <param name="limits">The service's limits; <see cref="ODataLimits.Default"/> when null.</param>
    /// <param name="serviceRoot">
    /// The service's public absolute URL (<c>https://api.example.com/odata</c>), for <c>@odata.context</c>,
    /// <c>@odata.nextLink</c> and the service document. When null those URLs are path-absolute
    /// (<c>/odata/$metadata#Orders</c>), which OData's JSON format allows: the request's Host header, which the client
    /// chooses, never reaches a payload. Set it for clients that need absolute URLs, or when a proxy serves the service
    /// under another path.
    /// </param>
    /// <exception cref="ArgumentException"><paramref name="serviceRoot"/> isn't an absolute http(s) URL without user information, a query or a fragment.</exception>
    public static ODataServiceBuilder<TSession> MapODataService<TSession>(this IEndpointRouteBuilder endpoints, string prefix, ODataLimits? limits = null, Uri? serviceRoot = null)
        where TSession : notnull =>
        MapCore<TSession>(endpoints, prefix, Options(limits, serviceRoot), nameof(serviceRoot), deferValidation: true);

    /// <summary>
    /// Maps an OData service, configures its entity sets in <paramref name="configure"/>, and validates every navigation
    /// target synchronously before returning (so missing target entity sets fail immediately during startup, before the
    /// host binds a port).
    /// </summary>
    public static ODataServiceBuilder<TSession> MapODataService<TSession>(this IEndpointRouteBuilder endpoints, string prefix, Action<ODataServiceBuilder<TSession>> configure, ODataLimits? limits = null, Uri? serviceRoot = null)
        where TSession : notnull
    {
        ArgumentNullException.ThrowIfNull(configure);
        return MapConfigured(endpoints, prefix, configure, Options(limits, serviceRoot), nameof(serviceRoot));
    }

    /// <summary>
    /// Maps an OData service with the given options: the service document (<c>{prefix}</c>), <c>{prefix}/$metadata</c>,
    /// and the entity sets mapped on the result with <see cref="ODataServiceBuilder{TSession}.MapEntitySet{T}"/> (or in
    /// <paramref name="configure"/>). Each request resolves one <typeparamref name="TSession"/> from its services, and
    /// every base query of the request uses it. A service mapped with <c>new ODataServiceOptions()</c> behaves as one
    /// mapped without options.
    /// </summary>
    /// <param name="options">The service's limits, public URL and the time zone of its DateTime members.</param>
    /// <param name="configure">
    /// When given, maps the entity sets; every navigation target is then validated before this returns (missing target
    /// entity sets fail during startup, before the host binds a port), as with the configure overload without options.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// The options' service root isn't an absolute http(s) URL without user information, a query or a fragment, or their
    /// limits are null.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">A limit is out of its range.</exception>
    /// <exception cref="InvalidOperationException">With <paramref name="configure"/>: a navigation leads to a type no entity set maps.</exception>
    /// <remarks>
    /// Its overload resolution priority is lower than the 1.3.1 overloads', so a call that compiled against those binds
    /// to them as before (C# 13 and later). C# 12 ignores the priority: a call whose second and third arguments are both
    /// null or <c>default</c> (<c>(prefix, null, null)</c>, <c>(prefix, default, default)</c>, mixed, or as a static call)
    /// is then ambiguous (CS0121); name the arguments or leave them out.
    /// </remarks>
    [System.Runtime.CompilerServices.OverloadResolutionPriority(-1)]
    public static ODataServiceBuilder<TSession> MapODataService<TSession>(this IEndpointRouteBuilder endpoints, string prefix, ODataServiceOptions options, Action<ODataServiceBuilder<TSession>>? configure = null)
        where TSession : notnull
    {
        ArgumentNullException.ThrowIfNull(options);
        return configure is null
            ? MapCore<TSession>(endpoints, prefix, options, nameof(options), deferValidation: true)
            : MapConfigured(endpoints, prefix, configure, options, nameof(options));
    }

    private static ODataServiceBuilder<TSession> MapConfigured<TSession>(IEndpointRouteBuilder endpoints, string prefix, Action<ODataServiceBuilder<TSession>> configure, ODataServiceOptions options, string optionsParameter)
        where TSession : notnull
    {
        var builder = MapCore<TSession>(endpoints, prefix, options, optionsParameter, deferValidation: false);
        configure(builder);
        builder.CheckNavigations();
        return builder;
    }

    // It is written into every payload: user information (https://user:pass@host/) would be disclosed in each.
    private static void CheckServiceRoot(Uri? serviceRoot, string paramName)
    {
        if (serviceRoot is not null && (!serviceRoot.IsAbsoluteUri || (serviceRoot.Scheme != Uri.UriSchemeHttps && serviceRoot.Scheme != Uri.UriSchemeHttp)
            || serviceRoot.UserInfo.Length > 0 || serviceRoot.Query.Length > 0 || serviceRoot.Fragment.Length > 0))
        {
            throw new ArgumentException("The service root must be an absolute http or https URL without user information, a query or a fragment.", paramName);
        }
    }

    private static ODataServiceOptions Options(ODataLimits? limits, Uri? serviceRoot) =>
        new() { Limits = limits ?? ODataLimits.Default, ServiceRoot = serviceRoot };

    /// <param name="optionsParameter">The caller's parameter that carried the settings, named in an ArgumentException.</param>
    private static ODataServiceBuilder<TSession> MapCore<TSession>(IEndpointRouteBuilder endpoints, string prefix, ODataServiceOptions options, string optionsParameter, bool deferValidation)
        where TSession : notnull
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(prefix);
        var serviceRoot = options.ServiceRoot;
        CheckServiceRoot(serviceRoot, optionsParameter);

        var effectiveLimits = options.Limits ?? throw new ArgumentException("The options' Limits are null.", optionsParameter);
        effectiveLimits.Validate();
        var zone = ODataTimeZone.From(options.DateTimeZone ?? throw new ArgumentException("The options' DateTimeZone is null.", optionsParameter), optionsParameter);

        var normalized = "/" + prefix.Trim('/');
        if (normalized == "/")
        {
            normalized = "";
        }

        var group = endpoints.MapGroup(normalized);
        var builder = new ODataServiceBuilder<TSession>(endpoints.ServiceProvider, group, normalized, effectiveLimits, serviceRoot, zone, deferValidation);
        group.MapGet("", new RequestDelegate(builder.WriteServiceDocumentAsync));
        group.MapGet("/$metadata", new RequestDelegate(builder.WriteMetadataAsync));
        return builder;
    }
}
