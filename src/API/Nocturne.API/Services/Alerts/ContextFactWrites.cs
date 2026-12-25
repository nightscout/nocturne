using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Alerts;

/// <summary>
/// The host's record-to-fact map (docs/alerts/engine-semantics.md §5.2): which context facts a
/// committed write of each V4 record type moves, and for each fact whether every write that moves it
/// announces itself (<see cref="IRecordChangePublisher"/>) and whether it also moves with the clock.
/// </summary>
/// <remarks>
/// A write evaluates the enabled rules that read a fact it moved (<see cref="AlertFactEvaluationScheduler"/>),
/// and the sweep may wait for a rule's next change only when every fact the rule reads
/// <see cref="SweepMayWaitFor"/>. An entry that names a fact the write does not move costs an
/// evaluation; one that misses a fact costs an alert, so an entry errs wide.
/// </remarks>
internal static class ContextFactWrites
{
    public const string Glucose = "glucose";
    public const string Predictions = "predictions";
    public const string Insulin = "insulin";
    public const string Carbs = "carbs";
    public const string Pump = "pump";
    public const string Aps = "aps";
    public const string Uploader = "uploader";
    public const string Transmitter = "transmitter";
    public const string StateSpans = "state_spans";
    public const string DeviceAges = "device_ages";
    public const string Trackers = "trackers";
    public const string Sleep = "sleep";
    public const string ActiveAlerts = "active_alerts";
    public const string DoNotDisturb = "do_not_disturb";
    public const string TimeZone = "time_zone";
    public const string SensorState = "sensor_state";
    public const string ApsDetermination = "aps_determination";
    public const string TargetRange = "target_range";
    public const string GlucoseSeries = "glucose_series";
    public const string Fluid = "fluid";

    /// <param name="EveryWriteAnnounces">
    /// Every write that moves the fact reaches the record-changed event and evaluates the rules that
    /// read it. Deduplication announces the types whose shown copy it re-picks, so a merge that moves a
    /// site change, a sensor start or a reading counts as a write.
    /// </param>
    /// <param name="MovesWithClock">
    /// The fact changes with no write: insulin and carbs on board decay, a temp basal or a scheduled
    /// basal depletes the reservoir estimate, a forecast ages, an uploader battery level stops being
    /// recent (<see cref="Nocturne.Core.Models.Battery.UploaderBatterySelection.RecentWindowMinutes"/>), and the tenant's calendar and the
    /// target-range schedule entry (<see cref="TargetRange"/>, which places a <c>glucose_bucket</c>) follow
    /// the local clock.
    /// <see cref="StateSpans"/>, <see cref="Trackers"/>, <see cref="Sleep"/> and <see cref="DoNotDisturb"/>
    /// are read as active at the evaluation's instant: a span, a run, a session or a window ends, and one
    /// recorded ahead starts, at an instant the context does not carry.
    /// </param>
    /// <remarks>
    /// <see cref="SensorState"/> is moved by a reading (one with no value is its own state) and by a
    /// <see cref="SensorStateReport"/> write, which announces itself. A reported state
    /// stops counting at an instant the context carries (<see cref="Nocturne.Core.Models.Alerts.SensorStateSnapshot.Until"/>), which
    /// the engine reports as a next change, so the fact does not move with the clock.
    /// <see cref="ApsDetermination"/> is moved only by an APS snapshot write, and goes stale at an
    /// instant the engine reports as a next change, so it does not move with the clock either.
    /// <see cref="TargetRange"/> is the schedule entry in effect, which changes at a schedule boundary
    /// with no write. The engine reports the boundary the context names, and the sweep evaluates a rule
    /// that reads the range and no clock there (<see cref="Engines.RuleTrees.FollowsTargetRange"/>). A rule
    /// on the wall clock does not wait for it: a failed read of the range names no boundary, and the next
    /// run then reads it again.
    /// <see cref="GlucoseSeries"/> is moved only by a reading write, including one that leaves the newest
    /// reading as it was: a late reading inside the window fills a hole. Its window ends at the newest
    /// reading, not at the clock, and the reading going stale is a next change the engine reports, as
    /// for <see cref="Glucose"/>, so it does not move with the clock.
    /// </remarks>
    internal readonly record struct FactTrigger(bool EveryWriteAnnounces, bool MovesWithClock);

    public static readonly IReadOnlyDictionary<string, FactTrigger> Facts = new Dictionary<string, FactTrigger>(StringComparer.Ordinal)
    {
        [Glucose] = new(EveryWriteAnnounces: true, MovesWithClock: false),
        [Predictions] = new(EveryWriteAnnounces: true, MovesWithClock: true),
        [Insulin] = new(EveryWriteAnnounces: false, MovesWithClock: true),
        [Carbs] = new(EveryWriteAnnounces: true, MovesWithClock: true),
        [Pump] = new(EveryWriteAnnounces: true, MovesWithClock: true),
        [Aps] = new(EveryWriteAnnounces: true, MovesWithClock: false),
        [Uploader] = new(EveryWriteAnnounces: true, MovesWithClock: true),
        [Transmitter] = new(EveryWriteAnnounces: true, MovesWithClock: false),
        [StateSpans] = new(EveryWriteAnnounces: true, MovesWithClock: true),
        [DeviceAges] = new(EveryWriteAnnounces: true, MovesWithClock: false),
        [Trackers] = new(EveryWriteAnnounces: true, MovesWithClock: true),
        [Sleep] = new(EveryWriteAnnounces: true, MovesWithClock: true),
        // The engine's notice, owed-close and test-fire excursions publish nothing, and the ones an
        // evaluation opens or closes evaluate nothing (AlertFactsChangedSubscriber).
        [ActiveAlerts] = new(EveryWriteAnnounces: false, MovesWithClock: false),
        [DoNotDisturb] = new(EveryWriteAnnounces: true, MovesWithClock: true),
        [TimeZone] = new(EveryWriteAnnounces: true, MovesWithClock: true),
        [SensorState] = new(EveryWriteAnnounces: true, MovesWithClock: false),
        [ApsDetermination] = new(EveryWriteAnnounces: true, MovesWithClock: false),
        [TargetRange] = new(EveryWriteAnnounces: true, MovesWithClock: true),
        [GlucoseSeries] = new(EveryWriteAnnounces: true, MovesWithClock: false),
        [Fluid] = new(EveryWriteAnnounces: true, MovesWithClock: false),
    };

    /// <summary>
    /// The facts a write of each V4 record type moves, derived ones included: an insulin delivery
    /// moves insulin on board, the reservoir estimate and the forecast. A type that moves none is
    /// listed empty, so every record type is a decision.
    /// </summary>
    /// <remarks>
    /// The stores of the other facts' rows have no V4 record and announce a model type in its place:
    /// the <see cref="TrackerDefinition"/> and <see cref="TrackerInstance"/> the trackers read, a
    /// <see cref="SleepSession"/>, a <see cref="FluidIntake"/>, an <see cref="AlertExcursion"/>, and a Do Not Disturb window
    /// (<see cref="DndWindowRecord"/>) or the schedule in the tenant's alert settings
    /// (<see cref="TenantAlertSettingsSnapshot"/>). A <see cref="PatientRecord"/> announces only when its
    /// timezone changes, the one field of it a fact reads. A <see cref="StateSpan"/> can be a pump suspension, which is
    /// a temp basal of 0 U/h where no record covers it.
    /// </remarks>
    public static readonly IReadOnlyDictionary<Type, string[]> MovedBy = new Dictionary<Type, string[]>
    {
        [typeof(SensorGlucose)] = [Glucose, SensorState, GlucoseSeries],
        [typeof(MeterGlucose)] = [],
        [typeof(Calibration)] = [],
        [typeof(BGCheck)] = [],
        [typeof(Note)] = [],
        [typeof(BolusCalculation)] = [],
        [typeof(Bolus)] = [Insulin, Pump, Predictions],
        [typeof(TempBasal)] = [Insulin, Pump, Predictions],
        [typeof(BasalInjection)] = [Insulin, Predictions],
        [typeof(CarbIntake)] = [Carbs, Predictions],
        [typeof(PumpSnapshot)] = [Pump, Insulin],
        [typeof(ApsSnapshot)] = [Aps, Insulin, Carbs, Predictions, ApsDetermination],
        [typeof(UploaderSnapshot)] = [Uploader, Transmitter],
        [typeof(SensorStateReport)] = [SensorState],
        [typeof(DeviceEvent)] = [DeviceAges, Pump],
        [typeof(SitePlacement)] = [],
        [typeof(ProfileActivation)] = [StateSpans, TimeZone, Glucose, Insulin, Carbs, Pump, Predictions, TargetRange, DoNotDisturb],
        [typeof(TherapySettings)] = [TimeZone, Insulin, Carbs, Predictions, TargetRange, DoNotDisturb],
        [typeof(BasalSchedule)] = [Insulin, Pump, Predictions],
        [typeof(CarbRatioSchedule)] = [Carbs, Predictions],
        [typeof(SensitivitySchedule)] = [Insulin, Carbs, Predictions],
        [typeof(TargetRangeSchedule)] = [Glucose, Predictions, TargetRange],
        [typeof(StateSpan)] = [StateSpans, Insulin],
        [typeof(TrackerDefinition)] = [Trackers],
        [typeof(TrackerInstance)] = [Trackers],
        [typeof(SleepSession)] = [Sleep],
        [typeof(FluidIntake)] = [Fluid],
        [typeof(AlertExcursion)] = [ActiveAlerts],
        [typeof(DndWindowRecord)] = [DoNotDisturb],
        [typeof(TenantAlertSettingsSnapshot)] = [DoNotDisturb],
        [typeof(PatientRecord)] = [TimeZone, TargetRange, DoNotDisturb],
    };

    /// <summary>
    /// Whether the sweep may wait for the next change of a rule that reads <paramref name="fact"/>:
    /// every write that moves it evaluates the rule, and nothing else does (§5.3). Only
    /// <see cref="Glucose"/>, <see cref="Aps"/>, <see cref="Transmitter"/>,
    /// <see cref="SensorState"/>, <see cref="ApsDetermination"/>, <see cref="DeviceAges"/>,
    /// <see cref="GlucoseSeries"/> and <see cref="Fluid"/> qualify.
    /// An unknown fact does not.
    /// </summary>
    public static bool SweepMayWaitFor(string fact) =>
        Facts.TryGetValue(fact, out var trigger) && trigger.EveryWriteAnnounces && !trigger.MovesWithClock;

    /// <summary>
    /// The facts <paramref name="batch"/> moved, by wire name, and whether a type other than a reading
    /// (<see cref="SensorGlucose"/>) moved the glucose fact.
    /// </summary>
    public static MovedFacts MovedIn(RecordsChanged batch)
    {
        var moved = new HashSet<string>(StringComparer.Ordinal);
        var glucoseWithoutReading = false;
        foreach (var change in batch.Changes)
        {
            if (!MovedBy.TryGetValue(change.RecordType, out var facts))
                continue;
            moved.UnionWith(facts);
            glucoseWithoutReading |= change.RecordType != typeof(SensorGlucose) && facts.Contains(Glucose);
        }
        return new MovedFacts(moved, glucoseWithoutReading);
    }
}
