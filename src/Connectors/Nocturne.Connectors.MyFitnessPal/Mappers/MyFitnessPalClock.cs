using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Models.Connectors;

namespace Nocturne.Connectors.MyFitnessPal.Mappers;

/// <summary>
///     The clock the diary's local dates and times are read with: the connector's fixed offset when one
///     is set, else the tenant's zone, else UTC.
/// </summary>
public sealed class MyFitnessPalClock(double timezoneOffsetHours, TenantZone tenantZone)
{
    private readonly TimeSpan _offset = TenantZone.FixedOffset(timezoneOffsetHours);

    /// <summary>Whether no offset is set, so the tenant's zone decides what the times are read in.</summary>
    public static bool NeedsTenantZone(double timezoneOffsetHours) =>
        TenantZone.FixedOffset(timezoneOffsetHours) == TimeSpan.Zero;

    /// <summary>Whether some times are read as UTC because no zone covers them.</summary>
    public bool ReadsAsUtc => _offset == TimeSpan.Zero && tenantZone.LeavesTimesUncovered;

    /// <summary>The zone in use at <paramref name="asOf"/>, and what named it.</summary>
    public ConnectorTimeZone InUseAt(DateTime asOf) =>
        _offset == TimeSpan.Zero ? tenantZone.InUseAt(asOf) : ConnectorTimeZone.OfOffset(_offset);

    /// <summary>The instant a local date and time names.</summary>
    public DateTimeOffset ToInstant(DateOnly date, TimeOnly time)
    {
        var wall = date.ToDateTime(time);
        if (_offset == TimeSpan.Zero && tenantZone.Resolve(wall) is { } instant)
            return new DateTimeOffset(instant.Utc, TimeSpan.Zero);

        return new DateTimeOffset(wall, _offset).ToUniversalTime();
    }

    /// <summary>Whether the local day <paramref name="date"/> ends before <paramref name="instant"/>.</summary>
    public bool EndsBefore(DateOnly date, DateTimeOffset instant) => ToInstant(date, TimeOnly.MaxValue) < instant;

    /// <summary>Whether some of the local day <paramref name="date"/> falls between the two instants.</summary>
    public bool Overlaps(DateOnly date, DateTimeOffset from, DateTimeOffset to) =>
        !EndsBefore(date, from) && ToInstant(date, TimeOnly.MinValue) <= to;
}
