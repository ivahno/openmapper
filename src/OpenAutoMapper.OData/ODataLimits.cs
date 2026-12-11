namespace OpenAutoMapper.OData;

/// <summary>
/// The limits of an OData service (<c>MapODataService(prefix, limits)</c>); the defaults are ADR 0004 D8's. Exceeding
/// one is a 400 LimitExceeded.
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

    /// <summary>The largest <c>$skip</c> accepted at the root and inside <c>$expand</c>.</summary>
    public int MaxSkip { get; init; } = 10_000;

    /// <summary>
    /// Operators, operands and calls per request: $filter, every $apply step, $orderby, every $expand option at every level
    /// and every expansion of a parameter alias count together. It also bounds what has no limit of its own: an <c>in</c>
    /// list (each item is a node), the <c>filter(…)</c> steps of <c>$apply</c> (each has at least one), its aggregates (two
    /// each: the expression and the alias) and the keys of <c>$orderby</c> (one each).
    /// </summary>
    public int MaxNodeCount { get; init; } = 100;

    /// <summary>How deep <c>$expand</c> may nest (<c>$expand=Lines($expand=Product)</c> is 2).</summary>
    public int MaxExpansionDepth { get; init; } = 2;

    /// <summary>How many <c>$expand</c> items a single request may include across all nesting levels.</summary>
    public int MaxExpandCount { get; init; } = 8;

    /// <summary>How deep any/all may nest within one expression.</summary>
    public int MaxAnyAllDepth { get; init; } = 2;

    /// <summary>any/all operators per request, over all its expressions (each is a correlated subquery).</summary>
    public int MaxAnyAllCount { get; init; } = 10;

    /// <summary>The longest query string, in characters.</summary>
    public int MaxQueryLength { get; init; } = 4096;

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

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(PageSize);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxTop);
        ArgumentOutOfRangeException.ThrowIfNegative(MaxSkip);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxNodeCount);
        ArgumentOutOfRangeException.ThrowIfNegative(MaxExpansionDepth);
        ArgumentOutOfRangeException.ThrowIfNegative(MaxExpandCount);
        ArgumentOutOfRangeException.ThrowIfNegative(MaxAnyAllDepth);
        ArgumentOutOfRangeException.ThrowIfNegative(MaxAnyAllCount);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxQueryLength);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxSqlLength);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxResponseRows);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxResponseBytes);
    }
}
