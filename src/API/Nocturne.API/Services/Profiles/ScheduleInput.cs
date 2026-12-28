using System.Text.RegularExpressions;
using Nocturne.API.Services.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.SetupHub;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Profiles;

/// <summary>
/// Reads the schedules a person typed, in guided setup or on the profile page, into the entries that are
/// stored. Each reader refuses an incomplete schedule and returns null for one left wholly blank.
/// </summary>
/// <exception cref="InputRefusedException">The schedule is incomplete or malformed; the message says how.</exception>
internal static partial class ScheduleInput
{
    /// <param name="entries">The time blocks as typed.</param>
    /// <param name="allowZero">
    /// Whether a block may be 0 U/hr. A pump runs one, so a profile copied from an app can hold it.
    /// </param>
    public static List<ScheduleEntry>? Basal(IReadOnlyList<TherapyEntryInput> entries, bool allowZero) =>
        Values(entries, "basal rates", allowZero) is { } values ? ProfileDecomposer.ConvertTimeValues(values) : null;

    public static List<ScheduleEntry>? CarbRatio(IReadOnlyList<TherapyEntryInput> entries) =>
        Values(entries, "carb ratios", allowZero: false) is { } values ? ProfileDecomposer.ConvertTimeValues(values) : null;

    /// <summary>Values are read in <paramref name="glucoseUnits"/> and stored in mg/dL.</summary>
    public static List<ScheduleEntry>? Sensitivity(IReadOnlyList<TherapyEntryInput> entries, string glucoseUnits)
    {
        const string schedule = "insulin sensitivity";
        if (Values(entries, schedule, allowZero: false) is not { } values)
            return null;

        var stored = ProfileDecomposer.ConvertSensitivityValues(values, glucoseUnits);
        // A small mmol/L value rounds to 0 mg/dL.
        return stored.All(e => e.Value > 0) ? stored : throw NotAboveZero(schedule);
    }

    /// <inheritdoc cref="Sensitivity"/>
    public static List<TargetRangeEntry>? Targets(IReadOnlyList<TargetEntryInput> entries, string glucoseUnits)
    {
        if (entries.All(e => e.Low is null && e.High is null))
            return null;
        CheckTimes(entries.Select(e => e.Time).ToList(), "target range");
        if (entries.Any(e => !IsPositive(e.Low) || !IsPositive(e.High)))
            throw new InputRefusedException("Every time block of the target range needs a low and a high above zero.");
        if (entries.Any(e => e.Low > e.High))
            throw new InputRefusedException("Each low target must not be above its high target.");

        var ordered = entries.OrderBy(e => e.Time, StringComparer.Ordinal).ToList();
        return ProfileDecomposer.MergeTargets(
            [.. ordered.Select(e => new TimeValue { Time = e.Time, Value = e.Low!.Value })],
            [.. ordered.Select(e => new TimeValue { Time = e.Time, Value = e.High!.Value })],
            glucoseUnits);
    }

    private static List<TimeValue>? Values(IReadOnlyList<TherapyEntryInput> entries, string schedule, bool allowZero)
    {
        if (entries.All(e => e.Value is null))
            return null;
        CheckTimes(entries.Select(e => e.Time).ToList(), schedule);
        if (entries.Any(e => !IsPositive(e.Value) && !(allowZero && e.Value is 0)))
            throw allowZero
                ? new InputRefusedException($"Every time block of the {schedule} needs a value of zero or above.")
                : NotAboveZero(schedule);

        return [.. entries.OrderBy(e => e.Time, StringComparer.Ordinal)
            .Select(e => new TimeValue { Time = e.Time, Value = e.Value!.Value })];
    }

    private static bool IsPositive(double? value) => value is > 0 and < double.PositiveInfinity;

    private static InputRefusedException NotAboveZero(string schedule) =>
        new($"Every time block of the {schedule} needs a value above zero.");

    [GeneratedRegex(@"^([01]\d|2[0-3]):[0-5]\d$")]
    private static partial Regex TimeOfDay();

    private static void CheckTimes(List<string> times, string schedule)
    {
        if (times.Count > ScheduleEntryTime.MaxEntries)
            throw new InputRefusedException($"The {schedule} can have at most {ScheduleEntryTime.MaxEntries} time blocks.");
        if (times.Any(t => !TimeOfDay().IsMatch(t)))
            throw new InputRefusedException($"Every time block of the {schedule} needs a start time.");
        if (times.Distinct().Count() != times.Count)
            throw new InputRefusedException($"The {schedule} has two time blocks starting at the same time.");
        if (!times.Contains("00:00"))
            throw new InputRefusedException($"The {schedule} needs a time block starting at midnight (00:00).");
    }
}
