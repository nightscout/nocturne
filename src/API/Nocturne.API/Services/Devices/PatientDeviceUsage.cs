using Nocturne.Core.Clinical.Devices;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Devices;

/// <summary>
/// The one rule that matches a record to a <see cref="PatientDevice"/> or a <see cref="PatientInsulin"/>: their
/// dates are local calendar dates, so a record matches on the person's local day, not its UTC day.
/// </summary>
internal static class PatientDeviceUsage
{
    private const int MaxUtcOffsetMinutes = 14 * 60;

    /// <summary>
    /// The local date of <paramref name="utc"/>: shifted by the record's own offset when it has a possible
    /// one, else placed by <paramref name="clock"/>.
    /// </summary>
    public static DateOnly LocalDate(DateTime utc, int? utcOffsetMinutes, DeviceDateClock? clock) =>
        utcOffsetMinutes is >= -MaxUtcOffsetMinutes and <= MaxUtcOffsetMinutes and var offset
            ? DateOnly.FromDateTime(utc.AddMinutes(offset))
            : clock?.LocalDate(utc) ?? DateOnly.FromDateTime(utc);

    public static bool Covers(PatientDevice device, DateOnly localDate) =>
        Covers(device.StartDate, device.EndDate, localDate);

    public static bool Covers(PatientInsulin insulin, DateOnly localDate) =>
        Covers(insulin.StartDate, insulin.EndDate, localDate);

    private static bool Covers(DateOnly? start, DateOnly? end, DateOnly localDate) =>
        (start is null || start <= localDate) && (end is null || end >= localDate);
}
