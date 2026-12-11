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
        MapCore<TSession>(endpoints, prefix, limits, serviceRoot, deferValidation: true);

    /// <summary>
    /// Maps an OData service, configures its entity sets in <paramref name="configure"/>, and validates every navigation
    /// target synchronously before returning (so missing target entity sets fail immediately during startup, before the
    /// host binds a port).
    /// </summary>
    public static ODataServiceBuilder<TSession> MapODataService<TSession>(this IEndpointRouteBuilder endpoints, string prefix, Action<ODataServiceBuilder<TSession>> configure, ODataLimits? limits = null, Uri? serviceRoot = null)
        where TSession : notnull
    {
        ArgumentNullException.ThrowIfNull(configure);
        var builder = MapCore<TSession>(endpoints, prefix, limits, serviceRoot, deferValidation: false);
        configure(builder);
        builder.CheckNavigations();
        return builder;
    }

    private static ODataServiceBuilder<TSession> MapCore<TSession>(IEndpointRouteBuilder endpoints, string prefix, ODataLimits? limits, Uri? serviceRoot, bool deferValidation)
        where TSession : notnull
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(prefix);
        // It is written into every payload: user information (https://user:pass@host/) would be disclosed in each.
        if (serviceRoot is not null && (!serviceRoot.IsAbsoluteUri || (serviceRoot.Scheme != Uri.UriSchemeHttps && serviceRoot.Scheme != Uri.UriSchemeHttp)
            || serviceRoot.UserInfo.Length > 0 || serviceRoot.Query.Length > 0 || serviceRoot.Fragment.Length > 0))
        {
            throw new ArgumentException("The service root must be an absolute http or https URL without user information, a query or a fragment.", nameof(serviceRoot));
        }

        var effectiveLimits = limits ?? ODataLimits.Default;
        effectiveLimits.Validate();

        var normalized = "/" + prefix.Trim('/');
        if (normalized == "/")
        {
            normalized = "";
        }

        var group = endpoints.MapGroup(normalized);
        var builder = new ODataServiceBuilder<TSession>(endpoints.ServiceProvider, group, normalized, effectiveLimits, serviceRoot, deferValidation);
        group.MapGet("", new RequestDelegate(builder.WriteServiceDocumentAsync));
        group.MapGet("/$metadata", new RequestDelegate(builder.WriteMetadataAsync));
        return builder;
    }
}
