namespace OpenAutoMapper.OData;

/// <summary>
/// The options of an OData service (<c>MapODataService(prefix, options)</c>): its limits, its public URL and the time
/// zone of its DateTime members. A service mapped without options behaves as one mapped with
/// <c>new ODataServiceOptions()</c>.
/// </summary>
public sealed class ODataServiceOptions
{
    private bool _resolved;
    private ODataTimeZone? _zone;

    internal static ODataServiceOptions Default { get; } = new();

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

    /// <summary>
    /// The time zone whose wall-clock time the DateTime members hold; <see cref="TimeZoneInfo.Utc"/> unless set (as 1.3.1).
    /// With another zone a DateTime value is written as an Edm.DateTimeOffset at the zone's offset for that time (a time
    /// that a DST change skips or repeats takes the standard offset, as Microsoft.AspNetCore.OData writes it), a
    /// DateTimeOffset literal compared with a DateTime member is converted to the zone's wall-clock time, and
    /// <c>now()</c> compared with one is the database server's UTC clock plus the zone's current offset. A DateTime member
    /// whose column holds instants (timestamptz, read with Kind Utc) is written as its instant in the zone and compared as
    /// an instant. Date parts (<c>year</c> … <c>second</c>, <c>date</c>, <c>time</c>) of a DateTime member are those of the
    /// stored value. Comparing a DateTime member with a DateTimeOffset member is then refused (400). DateTimeOffset, Date
    /// and TimeOfDay members are unchanged. Any zone works, a custom one too: the rules are .NET's, and no zone id is sent
    /// to the database.
    /// </summary>
    public TimeZoneInfo DateTimeZone { get; init; } = TimeZoneInfo.Utc;

    /// <summary>
    /// Validates limits and resolves <see cref="DateTimeZone"/> once (all properties are init-only), so reusing one
    /// <see cref="ODataServiceOptions"/> across <see cref="ODataQuery.Parse{T}(string, ODataServiceOptions?)"/> calls
    /// avoids repeated validation and <see cref="TimeZoneInfo.HasSameRules"/> checks.
    /// </summary>
    internal (ODataLimits Limits, ODataTimeZone? Zone) Resolve(string paramName)
    {
        if (_resolved)
        {
            return (Limits, _zone);
        }

        var limits = Limits ?? throw new ArgumentException("The options' Limits are null.", paramName);
        limits.Validate();
        var zone = ODataTimeZone.From(DateTimeZone ?? throw new ArgumentException("The options' DateTimeZone is null.", paramName), paramName);
        _zone = zone;
        Volatile.Write(ref _resolved, true);
        return (limits, zone);
    }
}
