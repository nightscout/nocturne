using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Treatments;

/// <summary>
/// The treatments a live client keeps: those of the last <see cref="Window"/>, those that still run, and the latest of
/// each type of <see cref="LatestOf"/>, as Nightscout's data loader reads them. What a connector's sync writes, or a
/// delete of a whole source takes, is told of these alone: it can cover years, and a client finds the rest in its next
/// read.
/// </summary>
internal static class CurrentTreatments
{
    public static readonly TimeSpan Window = TimeSpan.FromDays(2.5);

    /// <summary>The event types whose latest treatment is in force until the next one, each with how far back it is looked for.</summary>
    public static readonly IReadOnlyList<(string EventType, TimeSpan Within)> LatestOf =
    [
        (TreatmentTypes.ProfileSwitch, TimeSpan.FromDays(31 * 12)),
        (TreatmentTypes.SensorStart, TimeSpan.FromDays(62)),
        (TreatmentTypes.SensorChange, TimeSpan.FromDays(62)),
        (TreatmentTypes.SensorStop, TimeSpan.FromDays(62)),
        (TreatmentTypes.SiteChange, TimeSpan.FromDays(62)),
        (TreatmentTypes.InsulinChange, TimeSpan.FromDays(62)),
        (TreatmentTypes.PumpBatteryChange, TimeSpan.FromDays(62)),
    ];

    /// <summary>Whether <paramref name="record"/> is of the window or still runs at <paramref name="now"/>.</summary>
    public static bool Holds(object record, DateTime now) =>
        record switch
        {
            StateSpan span => span.StartTimestamp >= now - Window || span.EndTimestamp is not { } end || end > now,
            TempBasal temp => temp.StartTimestamp >= now - Window || (temp.EndTimestamp ?? temp.StartTimestamp + TempBasal.MaxDuration) > now,
            ProfileActivation { RequestedDurationMs: { } length } temporary when temporary.StartTimestamp.AddMilliseconds(length) > now => true,
            IV4Record other => other.Timestamp >= now - Window,
            _ => false,
        };

    /// <summary>The type of <see cref="LatestOf"/> a record is served as, or null.</summary>
    public static string? TypeOf(object record) =>
        record switch
        {
            ProfileActivation => TreatmentTypes.ProfileSwitch,
            DeviceEvent device => LatestOf.Select(latest => latest.EventType)
                .FirstOrDefault(type => TreatmentTypeMaps.DeviceEventTypeMap.TryGetValue(type, out var held) && held == device.EventType),
            _ => null,
        };
}
