using System.Text.Json;

namespace OpenAutoMapper.OData;

/// <summary>
/// The time zone a service's DateTime members hold their wall-clock time in (<see cref="ODataServiceOptions.DateTimeZone"/>).
/// A zone with UTC's rules has no instance: the service then writes and compares as 1.3.1 did. Its rules are .NET's
/// (<see cref="TimeZoneInfo"/>) wherever they apply, the database's never: no zone id is sent to the database.
/// </summary>
internal sealed class ODataTimeZone
{
    private ODataTimeZone(TimeZoneInfo zone)
    {
        Zone = zone;
    }

    public TimeZoneInfo Zone { get; }

    /// <summary>The zone of a service, or null for one with UTC's rules.</summary>
    public static ODataTimeZone? From(TimeZoneInfo zone, string paramName)
    {
        ArgumentNullException.ThrowIfNull(zone, paramName);
        return zone.HasSameRules(TimeZoneInfo.Utc) ? null : new ODataTimeZone(zone);
    }

    /// <summary>An instant as the zone's wall-clock time (what a DateTime member holds), DST rules included.</summary>
    public DateTime ToWallClock(DateTimeOffset instant) => TimeZoneInfo.ConvertTime(instant, Zone).DateTime;

    /// <summary>
    /// The zone's offset from UTC now, in seconds: what now() compared with a DateTime member adds to the database
    /// server's UTC clock. Taken when the request is composed.
    /// </summary>
    public int OffsetNowSeconds() => (int)Zone.GetUtcOffset(DateTimeOffset.UtcNow).TotalSeconds;

    /// <summary>
    /// A DateTime member's value as an Edm.DateTimeOffset in the zone, as Microsoft.AspNetCore.OData writes it. A value of
    /// Kind Unspecified (what readers return for datetime2 and timestamp) is wall-clock time in the zone, at the offset
    /// <see cref="TimeZoneInfo.GetUtcOffset(DateTime)"/> gives for it: a time a DST change skips or repeats takes the
    /// standard offset. A value of Kind Utc (Npgsql reads timestamptz so) or Local is an instant, shown in the zone. A
    /// value the offset would move outside DateTimeOffset's range (within hours of 0001-01-01 or 9999-12-31) is written
    /// at offset zero, as without a zone.
    /// </summary>
    public DateTimeOffset FromStored(DateTime value)
    {
        if (value.Kind != DateTimeKind.Unspecified)
        {
            var utc = value.ToUniversalTime();
            var instantOffset = Zone.GetUtcOffset(utc);
            var shifted = utc.Ticks + instantOffset.Ticks;
            return shifted < DateTime.MinValue.Ticks || shifted > DateTime.MaxValue.Ticks
                ? new DateTimeOffset(utc, TimeSpan.Zero)
                : new DateTimeOffset(shifted, instantOffset);
        }

        var offset = Zone.GetUtcOffset(value);
        var utcTicks = value.Ticks - offset.Ticks;
        return utcTicks < DateTime.MinValue.Ticks || utcTicks > DateTime.MaxValue.Ticks
            ? new DateTimeOffset(value, TimeSpan.Zero)
            : new DateTimeOffset(value, offset);
    }

    /// <summary>A DateTime member's value as an Edm.DateTimeOffset in the zone.</summary>
    public void WriteDateTime(Utf8JsonWriter writer, JsonEncodedText name, DateTime value) => writer.WriteString(name, FromStored(value));
}
