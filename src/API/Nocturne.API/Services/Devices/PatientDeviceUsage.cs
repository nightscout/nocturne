using Nocturne.Core.Clinical.Devices;
using Nocturne.Core.Models;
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
    /// <paramref name="utcOffsetMinutes"/> when a place can have it, else null: the record then needs a
    /// <see cref="DeviceDateClock"/>.
    /// </summary>
    public static int? PossibleOffset(int? utcOffsetMinutes) =>
        utcOffsetMinutes is >= -MaxUtcOffsetMinutes and <= MaxUtcOffsetMinutes ? utcOffsetMinutes : null;

    /// <summary>
    /// The local date of <paramref name="utc"/>: shifted by the record's own offset when it has a
    /// <see cref="PossibleOffset"/>, else placed by <paramref name="clock"/>.
    /// </summary>
    public static DateOnly LocalDate(DateTime utc, int? utcOffsetMinutes, DeviceDateClock? clock) =>
        utc.Date == DateTime.MinValue ? DateOnly.MinValue // The day before it cannot be written.
        : PossibleOffset(utcOffsetMinutes) is { } offset
            ? DateOnly.FromDateTime(utc.AddMinutes(offset))
            : clock?.LocalDate(utc) ?? DateOnly.FromDateTime(utc);

    public static bool Covers(PatientDevice device, DateOnly localDate) =>
        Covers(device.StartDate, device.EndDate, localDate);

    public static bool Covers(PatientInsulin insulin, DateOnly localDate) =>
        Covers(insulin.StartDate, insulin.EndDate, localDate);

    /// <summary>The <paramref name="devices"/> in use at some moment of [<paramref name="from"/>, <paramref name="to"/>).</summary>
    public static IEnumerable<PatientDevice> InUse(
        IEnumerable<PatientDevice> devices, DateTime from, DateTime to, DeviceDateClock clock)
    {
        var (start, end) = (from.ToMills(), to.ToMills());
        return devices.Where(d =>
        {
            var window = clock.Window(d.StartDate, d.EndDate, openEnd: long.MaxValue);
            return window.Start < end && window.End > start;
        });
    }

    private static bool Covers(DateOnly? start, DateOnly? end, DateOnly localDate) =>
        (start is null || start <= localDate) && (end is null || end >= localDate);
}
