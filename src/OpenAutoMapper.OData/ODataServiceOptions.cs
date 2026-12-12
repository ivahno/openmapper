namespace OpenAutoMapper.OData;

/// <summary>
/// The options of an OData service (<c>MapODataService(prefix, options)</c>): its limits and its public URL. A service
/// mapped without options behaves as one mapped with <c>new ODataServiceOptions()</c>.
/// </summary>
public sealed class ODataServiceOptions
{
    /// <summary>The service's limits (ADR 0004 D8); <see cref="ODataLimits.Default"/> unless set.</summary>
    public ODataLimits Limits { get; init; } = ODataLimits.Default;

    /// <summary>
    /// The service's public absolute URL (<c>https://api.example.com/odata</c>), for <c>@odata.context</c>,
    /// <c>@odata.nextLink</c> and the service document. When null those URLs are path-absolute
    /// (<c>/odata/$metadata#Orders</c>), which OData's JSON format allows: the request's Host header, which the client
    /// chooses, never reaches a payload. Set it for clients that need absolute URLs, or when a proxy serves the service
    /// under another path. It must be an absolute http(s) URL without user information, a query or a fragment.
    /// </summary>
    public Uri? ServiceRoot { get; init; }
}
