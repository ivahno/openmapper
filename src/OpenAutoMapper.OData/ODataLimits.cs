namespace OpenAutoMapper.OData;

/// <summary>
/// The limits of an OData service (<c>MapODataService(prefix, limits)</c>) or of a query parsed without one
/// (<c>ODataQuery.Parse(query, limits)</c>); the defaults are ADR 0004 D8's. Exceeding one is a 400 LimitExceeded.
/// </summary>
public sealed class ODataLimits
{
    public static ODataLimits Default { get; } = new();

    /// <summary>Rows per response page (server-driven paging writes <c>@odata.nextLink</c> beyond it).</summary>
    public int PageSize { get; init; } = 100;

    /// <summary>
    /// The largest <c>$top</c> accepted, also inside <c>$expand</c>; and the children an expansion returns per parent
    /// when it has no <c>$top</c> of its own.
    /// </summary>
    public int MaxTop { get; init; } = 100;

    /// <summary>
    /// Operators, operands and calls per request: $filter, every $apply step, every $expand option at every level and
    /// every expansion of a parameter alias count together.
    /// </summary>
    public int MaxNodeCount { get; init; } = 100;

    /// <summary>How deep <c>$expand</c> may nest (<c>$expand=Lines($expand=Product)</c> is 2).</summary>
    public int MaxExpansionDepth { get; init; } = 2;

    /// <summary>How deep any/all may nest within one expression.</summary>
    public int MaxAnyAllDepth { get; init; } = 2;

    /// <summary>any/all operators per request, over all its expressions (each is a correlated subquery).</summary>
    public int MaxAnyAllCount { get; init; } = 10;

    /// <summary>Transformations in <c>$apply</c> (<c>filter(…)/filter(…)/groupby(…)</c> is 3).</summary>
    public int MaxApplyTransformations { get; init; } = 10;

    /// <summary>Items in one <c>in</c> list.</summary>
    public int MaxInItems { get; init; } = 100;

    /// <summary>Keys in one <c>$orderby</c>.</summary>
    public int MaxOrderByKeys { get; init; } = 5;

    /// <summary>The longest query string, in characters.</summary>
    public int MaxQueryLength { get; init; } = 4096;

    /// <summary>
    /// How deep function calls may nest in an expression (<c>tolower(trim(Name))</c> is 2). SQL Server writes
    /// <c>indexof</c> as a subquery and allows 32 nested subqueries in a statement, so keep it low.
    /// </summary>
    public int MaxFunctionDepth { get; init; } = 8;

    /// <summary>
    /// The most SQL one request may compose, in characters, over all the statements of its round trip; composition
    /// stops with a 400 as soon as it is exceeded.
    /// </summary>
    public int MaxSqlLength { get; init; } = 256 * 1024;

    /// <summary>
    /// The most rows one response may hold: the page and every expanded row at every level. Each child statement returns
    /// at most one more, and reading stops with a 400 when the total passes it. The default fits a collection expanded at
    /// the defaults (100 parents x 100 children) with single-valued expansions on both levels; deeper fan-out needs a
    /// nested $top.
    /// </summary>
    public int MaxResponseRows { get; init; } = 25_000;

    /// <summary>
    /// The most JSON one response may buffer, in bytes (a 400 beyond it). It bounds memory: an expanded row's JSON is
    /// counted in its child buffer and again where it is copied into its parent's row or the body, so a response with
    /// one level of collection expansion is refused at a little over half of it.
    /// </summary>
    public long MaxResponseBytes { get; init; } = 32L * 1024 * 1024;
}
