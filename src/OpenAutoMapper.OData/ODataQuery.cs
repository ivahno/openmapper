using System.Globalization;
using OpenAutoMapper.OData.Composition;
using OpenAutoMapper.OData.Language;
using OpenAutoMapper.Sql;

namespace OpenAutoMapper.OData;

/// <summary>
/// A validated OData request for the entity type <typeparamref name="T"/>: <c>$select $filter $orderby $top $skip
/// $count $expand $apply</c> and parameter aliases (ADR 0004 D6), parsed against <typeparamref name="T"/>'s member
/// table. Every client mistake is an <see cref="ODataException"/>. Compose it around a base query with
/// <see cref="ApplyTo"/>.
/// </summary>
public sealed class ODataQuery<T>
    where T : IODataEntity<T>
{
    internal ODataQuery(ODataQueryPlan plan, ODataRequestInfo request)
    {
        Plan = plan;
        Request = request;
    }

    internal ODataQueryPlan Plan { get; }

    internal ODataRequestInfo Request { get; }

    /// <summary>
    /// Composes this request around a base query (ADR 0004 D3). Nothing runs until the result executes. Without an
    /// OData service the request can't name a navigation (<c>$expand</c>, <c>any</c>/<c>all</c>).
    /// </summary>
    public ODataSqlQuery<T> ApplyTo(SqlSource<T> source) => ApplyTo(source, null);

    /// <summary>As a service composes it: navigations read the source <paramref name="navigations"/> gives for their target type.</summary>
    internal ODataSqlQuery<T> ApplyTo(SqlSource<T> source, Func<ODataEntityType, NavigationSource>? navigations)
    {
        ArgumentNullException.ThrowIfNull(source);
        return new ODataSqlQuery<T>(this, source, navigations);
    }

    internal static ODataQuery<T> Create(IReadOnlyList<KeyValuePair<string, string>> raw, ODataRequestKind kind, string? key, ODataLimits limits, ODataRequestInfo request)
    {
        var (options, aliases) = ODataParser.Collect(raw);
        var plan = ODataParser.Parse(T.EntityType, options, aliases, kind, key, limits);
        return new ODataQuery<T>(plan, request);
    }
}

/// <summary>Parses OData requests without HTTP (hosting binds them from the request itself).</summary>
public static class ODataQuery
{
    /// <summary>
    /// Parses a query string such as <c>$filter=Total gt 100&amp;$top=10</c> (a leading '?' is allowed). Names and values
    /// are decoded as a browser encodes them and ASP.NET Core's <c>Request.Query</c> decodes them: '+' is a space and
    /// <c>%2B</c> a plus sign. Without HTTP, use the result with <see cref="ODataSqlQuery{T}.ToListAsync"/>.
    /// </summary>
    public static ODataQuery<T> Parse<T>(string? queryString, ODataLimits? limits = null)
        where T : IODataEntity<T>
    {
        limits ??= ODataLimits.Default;
        var text = queryString ?? "";
        if (text.StartsWith('?'))
        {
            text = text[1..];
        }

        CheckLength(text.Length, limits);

        var raw = new List<KeyValuePair<string, string>>();
        foreach (var part in text.Split('&'))
        {
            if (part.Length == 0)
            {
                continue;
            }

            var eq = part.IndexOf('=', StringComparison.Ordinal);
            var name = eq < 0 ? part : part[..eq];
            var value = eq < 0 ? "" : part[(eq + 1)..];
            raw.Add(new(Decode(name), Decode(value)));
        }

        return Parse<T>(raw, limits);
    }

    private static string Decode(string text) => Uri.UnescapeDataString(text.Replace('+', ' '));

    /// <summary><see cref="ODataLimits.MaxQueryLength"/>, checked on the query string as it arrives, before it is parsed.</summary>
    internal static void CheckLength(int length, ODataLimits limits)
    {
        if (length > limits.MaxQueryLength)
        {
            throw ODataException.BadRequest("LimitExceeded", $"The query string is longer than {limits.MaxQueryLength.ToString(CultureInfo.InvariantCulture)} characters.");
        }
    }

    /// <summary>Parses decoded query options (name, value), e.g. from a request's query collection.</summary>
    public static ODataQuery<T> Parse<T>(IEnumerable<KeyValuePair<string, string>> options, ODataLimits? limits = null)
        where T : IODataEntity<T>
    {
        ArgumentNullException.ThrowIfNull(options);
        limits ??= ODataLimits.Default;
        var raw = options.ToList();
        return ODataQuery<T>.Create(raw, ODataRequestKind.Collection, null, limits, new ODataRequestInfo
        {
            ServiceRoot = "",
            EntitySet = T.EntityType.Name,
            RequestUrl = "",
            RawQuery = raw,
            PageSize = limits.PageSize,
        });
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
