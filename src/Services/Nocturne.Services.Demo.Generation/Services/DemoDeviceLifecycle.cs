using System.Globalization;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;

namespace Nocturne.Services.Demo.Services;

/// <summary>A single device lifecycle change (Nightscout treatment EventType + UTC time).</summary>
public sealed record DeviceChangeEvent(string EventType, DateTime TimestampUtc);

/// <summary>
/// A tracker definition to seed alongside the device schedule. Instances are
/// derived from the <see cref="DeviceChangeEvent"/>s whose EventType matches
/// <see cref="TriggerEventType"/>: each event starts an instance and completes
/// the previous one, leaving the most recent instance running.
/// </summary>
public sealed record TrackerSeedSpec(
    string Name,
    TrackerCategory Category,
    string Icon,
    int LifespanHours,
    string TriggerEventType,
    CompletionReason CompletionReason);

/// <summary>
/// Deterministic device-change schedule (sensor, infusion site, reservoir, pump
/// battery). Emitted as treatments so the normal decomposer produces
/// <c>DeviceEvent</c>s — which is what drives the dashboard age pills
/// (SAGE/CAGE/IAGE/BAGE) and the site-change-impact report. Change days are
/// anchored to the calendar (day-number modulo cycle, shifted by the person's seed), so ages look realistic
/// at any seed time and re-seeding reproduces the same schedule.
/// </summary>
public static class DemoDeviceLifecycle
{
    private sealed record DeviceKind(TrackerSeedSpec Tracker, int CycleDays, int Phase, int HourOfDay, bool OnPump = false);

    private static readonly DeviceKind[] Kinds =
    [
        new(new TrackerSeedSpec("CGM Sensor", TrackerCategory.Sensor, "radio", 240,
            TreatmentTypes.SensorStart, CompletionReason.Completed), CycleDays: 10, Phase: 3, HourOfDay: 9),
        new(new TrackerSeedSpec("Infusion Site", TrackerCategory.Cannula, "syringe", 72,
            TreatmentTypes.SiteChange, CompletionReason.Completed), CycleDays: 3, Phase: 1, HourOfDay: 20, OnPump: true),
        new(new TrackerSeedSpec("Reservoir", TrackerCategory.Reservoir, "cylinder", 72,
            TreatmentTypes.InsulinChange, CompletionReason.Refilled), CycleDays: 3, Phase: 1, HourOfDay: 20, OnPump: true),
        new(new TrackerSeedSpec("Pump Battery", TrackerCategory.Battery, "battery", 504,
            TreatmentTypes.PumpBatteryChange, CompletionReason.Completed), CycleDays: 21, Phase: 8, HourOfDay: 19, OnPump: true),
    ];

    /// <summary>
    /// Tracker definitions matching the generated schedule of <paramref name="archetype"/>: those of the host
    /// when there is none, and without the pump's for a person who has no pump.
    /// </summary>
    public static IReadOnlyList<TrackerSeedSpec> TrackerSpecsFor(DemoArchetype? archetype) =>
        KindsFor(archetype).Select(k => k.Tracker).ToList();

    private static IEnumerable<DeviceKind> KindsFor(DemoArchetype? archetype) =>
        Kinds.Where(k => !k.OnPump || archetype?.HasPump != false);

    /// <summary>
    /// All device changes in the window up to <paramref name="localNow"/>, chronological. One extra
    /// cycle before the window is included per kind so every age has a defined start even on short
    /// backfills. Timestamps are UTC.
    /// </summary>
    public static List<DeviceChangeEvent> GenerateSchedule(
        DateTime localNow, int backfillDays, DemoClock clock, DemoArchetype? archetype = null)
    {
        var events = new List<DeviceChangeEvent>();
        foreach (var kind in KindsFor(archetype))
        {
            for (var d = backfillDays + kind.CycleDays; d >= 0; d--)
            {
                var local = ChangeTimeOn(localNow.Date.AddDays(-d), kind.Tracker.TriggerEventType, archetype);
                if (local is null || local > localNow)
                    continue;
                events.Add(new DeviceChangeEvent(kind.Tracker.TriggerEventType, clock.ToUtc(local.Value)));
            }
        }

        return events.OrderBy(e => e.TimestampUtc).ToList();
    }

    /// <summary>
    /// The local change time of the given kind on <paramref name="localDay"/>,
    /// or null when that calendar day is not a change day. The single source of
    /// the day-number modulo anchoring and per-day jitter, so consumable levels
    /// in device status and the calibration schedule agree with the seeded
    /// DeviceEvents.
    /// </summary>
    public static DateTime? ChangeTimeOn(DateTime localDay, string eventType, DemoArchetype? archetype = null)
    {
        var kind = Kinds.FirstOrDefault(k => k.Tracker.TriggerEventType == eventType);
        if (kind is null)
            return null;

        var day = localDay.Date;
        var dayNumber = (int)(day.Ticks / TimeSpan.TicksPerDay);
        if ((dayNumber % kind.CycleDays + kind.CycleDays) % kind.CycleDays != PhaseOf(kind, archetype))
            return null;

        var jitter = DayScenarios.RngFor(day, $"device:{eventType}", archetype);
        return day.AddHours(kind.HourOfDay).AddMinutes(jitter.Next(-90, 90));
    }

    /// <summary>
    /// The day of the cycle a kind changes on: the host's own, shifted for a person by a roll on their seed, so two people
    /// do not change sensors and sites on the same days. The roll is on the cycle's length, so the site and the reservoir,
    /// which share a cycle, still change together.
    /// </summary>
    private static int PhaseOf(DeviceKind kind, DemoArchetype? archetype) =>
        archetype is null
            ? kind.Phase
            : (kind.Phase + DayScenarios.Roll(PhaseAnchor, $"device-phase:{kind.CycleDays}", kind.CycleDays, archetype)) % kind.CycleDays;

    private static readonly DateTime PhaseAnchor = new(2000, 1, 1);

    /// <summary>
    /// Time since the most recent change of the given kind at or before
    /// <paramref name="localTime"/>.
    /// </summary>
    public static TimeSpan TimeSinceLastChange(DateTime localTime, string eventType, DemoArchetype? archetype = null)
    {
        var kind = Kinds.FirstOrDefault(k => k.Tracker.TriggerEventType == eventType);
        if (kind is null)
            return TimeSpan.Zero;

        for (var back = 0; back <= kind.CycleDays * 2; back++)
        {
            var changeAt = ChangeTimeOn(localTime.Date.AddDays(-back), eventType, archetype);
            if (changeAt is not null && changeAt <= localTime)
                return localTime - changeAt.Value;
        }

        // Unreachable with a valid phase; degrade to one full cycle.
        return TimeSpan.FromDays(kind.CycleDays);
    }

    /// <summary>
    /// The change event as a Nightscout treatment; the treatment decomposer maps
    /// the EventType to the corresponding <c>DeviceEventType</c>.
    /// </summary>
    public static Treatment ToTreatment(DeviceChangeEvent change, string dataSource) => new()
    {
        EventType = change.EventType,
        Mills = change.TimestampUtc.ToMills(),
        Created_at = change.TimestampUtc.ToString("o", CultureInfo.InvariantCulture),
        EnteredBy = "demo-user",
        DataSource = dataSource,
    };
}
