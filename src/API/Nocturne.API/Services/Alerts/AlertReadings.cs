using Nocturne.Core.Alerts.Native;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Alerts;

/// <summary>
/// The reading an alert context is built from (docs/alerts/engine-semantics.md §4): the newest
/// canonical reading dated no later than now plus the engine's clock tolerance
/// (<see cref="RustAlertEngine.ClockTolerance"/>). A reading dated further ahead is skipped until
/// its time comes within the tolerance, so the readings that arrive meanwhile keep driving the
/// rules. While the CGM named the primary sends (<see cref="ICanonicalGlucoseService.GetPrimaryAsync(DateTime, CancellationToken)"/>),
/// it is that CGM's newest reading with a value instead. Stored data and the canonical stream charts
/// and statistics read are untouched.
/// </summary>
internal static class AlertReadings
{
    /// <summary>How far before a reading with no value an alert context looks for one with a value.</summary>
    internal static readonly TimeSpan UsableReadingLookback = TimeSpan.FromHours(24);

    /// <summary>
    /// Whether <paramref name="reading"/> carries a glucose value an alert reads
    /// (<see cref="SensorGlucoseQualityRules.HasUsableValue"/>): an untrusted reading has none.
    /// </summary>
    public static bool HasValue(SensorGlucose reading) => reading.HasUsableValue();

    /// <summary>
    /// The <see cref="UsableLookBack"/> for <paramref name="newest"/>, a reading with no value,
    /// read at most <see cref="UsableReadingLookback"/> before it.
    /// </summary>
    public static async Task<UsableLookBack> LookBackAsync(
        ICanonicalGlucoseService canonical, SensorGlucose newest, CancellationToken ct)
    {
        var since = newest.Timestamp - UsableReadingLookback;
        var usable = await canonical.GetLatestUsableAsync(since, newest.Timestamp, ct);
        var first = await canonical.GetEarliestAsync(usable?.Timestamp ?? since, newest.Timestamp, after: usable, ct);
        var valueless = first?.Timestamp ?? newest.Timestamp;
        return new UsableLookBack(usable, usable?.Timestamp ?? valueless, valueless);
    }

    /// <summary>
    /// What an alert context at any time reads from <paramref name="selected"/>, the reading
    /// <see cref="SelectAsync"/> selected: it, or with no value in it, what is found behind it. With no
    /// reading selected the last signal is <paramref name="lastSignalAt"/>.
    /// </summary>
    public static async Task<UsableReading> UsableAsync(
        ICanonicalGlucoseService canonical, SensorGlucose? selected, DateTime? lastSignalAt, CancellationToken ct)
    {
        if (selected is null)
            return new UsableReading(null, lastSignalAt);
        if (HasValue(selected))
            return new UsableReading(selected, selected.Timestamp);
        var back = await LookBackAsync(canonical, selected, ct);
        return new UsableReading(null, back.At, (selected, back));
    }

    /// <summary>
    /// <paramref name="selected"/> when it has a value and is at most
    /// <see cref="AlertRuleGlucoseFreshness.Default"/> old, the bar for telling a person, or a smart
    /// snooze, what their glucose is now: an older value would describe somebody who may have moved on.
    /// </summary>
    public static SensorGlucose? Fresh(SensorGlucose? selected, DateTime now) =>
        selected is not null && HasValue(selected) && now - selected.Timestamp <= AlertRuleGlucoseFreshness.Default
            ? selected
            : null;

    /// <summary>The latest timestamp a reading an alert context reads at <paramref name="now"/> may have.</summary>
    public static DateTime Bound(DateTime now) => now + RustAlertEngine.ClockTolerance();

    /// <summary>
    /// Whether a record dated <paramref name="at"/> was dated beyond the <see cref="Bound"/> when the
    /// server stored it at <paramref name="storedAt"/>. Judged at arrival, it does not change when the
    /// record is read or folded again.
    /// </summary>
    public static bool AheadOfArrival(DateTime at, DateTime storedAt) => at > Bound(storedAt);

    /// <summary>
    /// The selected reading and the newest stored one.
    /// </summary>
    public static async Task<AlertReadingSelection> SelectAsync(
        ICanonicalGlucoseService canonical, DateTime now, CancellationToken ct)
    {
        var newest = await canonical.GetLatestAsync(ct);
        if (newest is not null && await canonical.GetPrimaryAsync(now, ct) is { } primary)
            return new AlertReadingSelection(primary, newest, OfPrimary: true);

        var bound = Bound(now);
        return newest is null || newest.Timestamp <= bound
            ? new AlertReadingSelection(newest, newest)
            : new AlertReadingSelection(await canonical.GetLatestAsync(bound, ct), newest);
    }
}

/// <summary>
/// What an alert context reads when its reading has no glucose value: the newest reading before it
/// that has one, which <c>signal_loss</c> and <c>staleness</c> measure from, and the first reading
/// with no value after that, when the sensor's <see cref="SensorState.NoValue"/>
/// state began.
/// </summary>
/// <param name="Usable">The newest reading with a value within <see cref="AlertReadings.UsableReadingLookback"/>, or null.</param>
/// <param name="At">
/// What <see cref="Nocturne.Core.Models.SensorContext.LastReadingAt"/> is: <paramref name="Usable"/>'s
/// time, or with none the oldest reading of the look back, since the outage is at least that old.
/// </param>
/// <param name="ValuelessSince">The first reading with no value after <paramref name="Usable"/>.</param>
internal sealed record UsableLookBack(SensorGlucose? Usable, DateTime At, DateTime ValuelessSince);

/// <summary>What the newest selectable reading gives an alert context (<see cref="AlertReadings.UsableAsync"/>).</summary>
/// <param name="Reading">The selected reading when it has a glucose value.</param>
/// <param name="At">What <see cref="Nocturne.Core.Models.SensorContext.LastReadingAt"/> is, or null for a tenant that has had no reading.</param>
/// <param name="Valueless">The selected reading when it has no glucose value, with what was found behind it.</param>
internal sealed record UsableReading(
    SensorGlucose? Reading,
    DateTime? At,
    (SensorGlucose Newest, UsableLookBack Back)? Valueless = null);

/// <param name="Selected">The reading the alert context is built from, or null when no reading is selectable.</param>
/// <param name="Newest">
/// The newest stored reading by timestamp, which differs from <paramref name="Selected"/> when it was skipped or the
/// primary CGM's was selected.
/// </param>
/// <param name="OfPrimary">Whether <paramref name="Selected"/> is the primary CGM's, so what goes with it reads that CGM alone.</param>
public sealed record AlertReadingSelection(SensorGlucose? Selected, SensorGlucose? Newest, bool OfPrimary = false);
