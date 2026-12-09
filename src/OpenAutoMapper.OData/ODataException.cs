using System.Diagnostics.CodeAnalysis;

namespace OpenAutoMapper.OData;

/// <summary>
/// A request the service can't answer, with the HTTP status and OData error code to report: 400 for client mistakes
/// (syntax, unknown members, type errors, limits, unsupported features, each named), 404 for an unknown key, 503 for a
/// query that ran past its timeout. Client input never yields a 500 (ADR 0004 D8). An application's own code (the base
/// query lambda of an entity set, a helper in it) may throw one too, e.g. <c>new ODataException(400, "MissingTenant",
/// "The request has no tenant.")</c>. For a 5xx the <see cref="Exception.InnerException"/> carries what the client isn't
/// told; the service logs it.
/// </summary>
[SuppressMessage("Design", "CA1032:Implement standard exception constructors", Justification = "An OData error always has its HTTP status and OData error code: without them it could only be answered as a 500.")]
public sealed class ODataException : Exception
{
    /// <param name="status">The HTTP status: 400 for a client mistake, 404 for an unknown key, 503 for a busy service.</param>
    /// <param name="code">The OData error code, e.g. "MissingTenant".</param>
    /// <param name="message">What the client is told.</param>
    /// <param name="target">The query option (or alias) the error is about, if any.</param>
    /// <param name="innerException">What the client isn't told; the service logs it for a 5xx.</param>
    public ODataException(int status, string code, string message, string? target = null, Exception? innerException = null)
        : base(message, innerException)
    {
        Status = status;
        Code = code;
        Target = target;
    }

    /// <summary>The HTTP status: 400, 404 or 503 (or what the application's own code chose).</summary>
    public int Status { get; }

    /// <summary>The OData error code ("SyntaxError", "UnknownProperty", "NotSupported", …).</summary>
    public string Code { get; }

    /// <summary>The query option (or alias) the error is about, when there is one.</summary>
    public string? Target { get; }

    /// <summary>For a 503 the client may simply repeat: the Retry-After header's seconds.</summary>
    internal int? RetryAfterSeconds { get; init; }

    internal static ODataException BadRequest(string code, string message, string? target = null) => new(400, code, message, target);

    internal static ODataException NotSupported(string feature, string? target = null) =>
        new(400, "NotSupported", $"{feature} is not supported by this service.", target);
}
