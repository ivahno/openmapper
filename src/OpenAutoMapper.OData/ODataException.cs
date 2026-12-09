namespace OpenAutoMapper.OData;

/// <summary>
/// A request the service can't answer, with the HTTP status and OData error code to report: 400 for client mistakes
/// (syntax, unknown members, type errors, limits, unsupported features, each named), 404 for an unknown key, 501 for a
/// request the base queries can't compose (a member no column fills, two hoisted WITH lists in one statement), 503 for
/// a query that ran past its timeout. Client input never yields a 500 (ADR 0004 D8). For 501 and 503 the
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
