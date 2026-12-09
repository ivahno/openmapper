using OpenAutoMapper.OData.Composition;
using OpenAutoMapper.OData.Language;
using OpenAutoMapper.Sql;

namespace OpenAutoMapper.OData;

/// <summary>
/// A validated OData request for the entity type <typeparamref name="T"/>: <c>$select $filter $orderby $top $skip
/// $count $expand $apply</c> and parameter aliases (ADR 0004 D6), parsed against <typeparamref name="T"/>'s member
/// table. Every client mistake is an <see cref="ODataException"/>.
/// </summary>
internal sealed class ODataQuery<T>
    where T : IODataEntity<T>
{
    private ODataQuery(ODataQueryPlan plan, ODataRequestInfo request)
    {
        Plan = plan;
        Request = request;
    }

    public ODataQueryPlan Plan { get; }

    public ODataRequestInfo Request { get; }

    /// <summary>
    /// Composes this request around a base query (ADR 0004 D3); navigations read the source <paramref name="navigations"/>
    /// gives for their target type. Nothing runs until the result executes.
    /// </summary>
    public ODataSqlQuery<T> ApplyTo(SqlSource<T> source, Func<ODataEntityType, NavigationSource> navigations)
    {
        ArgumentNullException.ThrowIfNull(source);
        return new ODataSqlQuery<T>(this, source, navigations);
    }

    public static ODataQuery<T> Create(IReadOnlyList<KeyValuePair<string, string>> raw, ODataRequestKind kind, string? key, ODataLimits limits, ODataRequestInfo request)
    {
        var (options, aliases) = ODataParser.Collect(raw);
        var plan = ODataParser.Parse(T.EntityType, options, aliases, kind, key, limits);
        return new ODataQuery<T>(plan, request);
    }
}

/// <summary>What the response needs to know about the request: URLs, the raw options (for nextLink), the page size.</summary>
internal sealed class ODataRequestInfo
{
    /// <summary>The configured absolute service root, or /pathbase/prefix; without a trailing '/'.</summary>
    public required string ServiceRoot { get; init; }

    public required string EntitySet { get; init; }

    /// <summary>The collection's URL without a query string (path-absolute unless a service root is configured).</summary>
    public required string RequestUrl { get; init; }

    public required IReadOnlyList<KeyValuePair<string, string>> RawQuery { get; init; }

    public required int PageSize { get; init; }
}
