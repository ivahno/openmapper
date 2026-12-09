namespace OpenAutoMapper.OData;

/// <summary>
/// A request the service can't answer, with the HTTP status and OData error code to report: 400 for client mistakes
/// (syntax, unknown members, type errors, limits, unsupported features, each named), 404 for an unknown key, 501 for a
/// navigation the endpoint declares no source for or a request its base queries can't compose, 503 for a query that
/// ran past its timeout. Client input never yields a 500 (ADR 0004 D8). For 501 and 503 the
/// <see cref="Exception.InnerException"/> carries what the client isn't told; hosting logs it.
/// </summary>
public sealed class ODataException : Exception
{
    public ODataException()
        : this(400, "BadRequest", "The request is not valid.")
    {
    }

    public ODataException(string message)
        : this(400, "BadRequest", message)
    {
    }

    public ODataException(string message, Exception innerException)
        : base(message, innerException)
    {
        Status = 400;
        Code = "BadRequest";
    }

    public ODataException(int status, string code, string message, string? target = null)
        : this(status, code, message, target, null)
    {
    }

    public ODataException(int status, string code, string message, string? target, Exception? innerException)
        : base(message, innerException)
    {
        Status = status;
        Code = code;
        Target = target;
    }

    /// <summary>The HTTP status: 400, 404, 501 or 503.</summary>
    public int Status { get; }

    /// <summary>The OData error code ("SyntaxError", "UnknownProperty", "NotSupported", …).</summary>
    public string Code { get; }

    /// <summary>The query option (or alias) the error is about, when there is one.</summary>
    public string? Target { get; }

    internal static ODataException BadRequest(string code, string message, string? target = null) => new(400, code, message, target);

    internal static ODataException NotSupported(string feature, string? target = null) =>
        new(400, "NotSupported", $"{feature} is not supported by this service.", target);
}

/// <summary>Per entity set limits (ADR 0004 D8 defaults).</summary>
public sealed class ODataLimits
{
    public static ODataLimits Default { get; } = new();

    /// <summary>Rows per response page (server-driven paging writes <c>@odata.nextLink</c> beyond it).</summary>
    public int PageSize { get; init; } = 100;

    /// <summary>The largest <c>$top</c> accepted, also inside <c>$expand</c>.</summary>
    public int MaxTop { get; init; } = 100;

    /// <summary>
    /// Operators, operands and calls per request: $filter, every $apply step, every $expand option at every level and
    /// every expansion of a parameter alias count together.
    /// </summary>
    public int MaxNodeCount { get; init; } = 100;

    public int MaxExpansionDepth { get; init; } = 2;

    /// <summary>How deep any/all may nest within one expression.</summary>
    public int MaxAnyAllDepth { get; init; } = 2;

    /// <summary>any/all operators per request, over all its expressions (each is a correlated subquery).</summary>
    public int MaxAnyAllCount { get; init; } = 10;

    /// <summary>Transformations in <c>$apply</c> (<c>filter(…)/filter(…)/groupby(…)</c> is 3).</summary>
    public int MaxApplyTransformations { get; init; } = 10;

    public int MaxInItems { get; init; } = 100;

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
