using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using OpenAutoMapper.OData;

namespace Microsoft.AspNetCore.Builder;

/// <summary>Maps an OData service (ADR 0004 D5) on minimal APIs.</summary>
public static class ODataEndpointRouteBuilderExtensions
{
    /// <summary>
    /// Maps the service document (<c>{prefix}</c>) and <c>{prefix}/$metadata</c>; map entity sets on the result with
    /// <see cref="ODataServiceBuilder.MapEntitySet{T, TSession}"/>.
    /// </summary>
    public static ODataServiceBuilder MapODataService(this IEndpointRouteBuilder endpoints, string prefix)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(prefix);
        var normalized = "/" + prefix.Trim('/');
        if (normalized == "/")
        {
            normalized = "";
        }

        var group = endpoints.MapGroup(normalized);
        var builder = new ODataServiceBuilder(group, normalized);
        group.MapGet("", new RequestDelegate(builder.WriteServiceDocumentAsync));
        group.MapGet("/$metadata", new RequestDelegate(builder.WriteMetadataAsync));
        return builder;
    }
}
