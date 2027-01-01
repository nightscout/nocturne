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

    /// <summary>
    /// The sensitivities typed in place of <paramref name="stored"/>, as <see cref="Sensitivity"/> reads them and
    /// <see cref="KeepUnchanged(List{ScheduleEntry}, IReadOnlyList{TherapyEntryInput}, List{ScheduleEntry}, string)"/> keeps them.
    /// </summary>
    public static List<ScheduleEntry> CorrectedSensitivity(
        IReadOnlyList<TherapyEntryInput>? typed, List<ScheduleEntry> stored, string glucoseUnits)
    {
        var entries = Sensitivity(typed ?? [], glucoseUnits) ?? throw Blank();
        KeepUnchanged(entries, typed!, stored, glucoseUnits);
        return entries;
    }

    /// <summary>As <see cref="CorrectedSensitivity"/>, for targets.</summary>
    public static List<TargetRangeEntry> CorrectedTargets(
        IReadOnlyList<TargetEntryInput>? typed, List<TargetRangeEntry> stored, string glucoseUnits)
    {
        var entries = Targets(typed ?? [], glucoseUnits) ?? throw Blank();
        KeepUnchanged(entries, typed!, stored, glucoseUnits);
        return entries;
    }

    public static InputRefusedException Blank() => new("Enter a value for each time block.");

    /// <summary>
    /// Gives a block whose value is the stored one as shown its stored value back: mmol/L is shown to one
    /// decimal, so a block the person did not touch would otherwise move by up to 1 mg/dL with every save.
    /// </summary>
    private static double Kept(double entered, double typed, double? stored, string glucoseUnits) =>
        stored is { } value && ProfileDecomposer.FromMgdl(value, glucoseUnits).Equals(typed) ? value : entered;

    /// <inheritdoc cref="Kept"/>
    public static void KeepUnchanged(
        List<ScheduleEntry> entries, IReadOnlyList<TherapyEntryInput> typed, List<ScheduleEntry>? stored, string glucoseUnits)
    {
        foreach (var entry in entries)
        {
            entry.Value = Kept(
                entry.Value, typed.First(e => e.Time == entry.Time).Value!.Value,
                stored?.FirstOrDefault(e => e.Time == entry.Time)?.Value, glucoseUnits);
        }
    }

    /// <summary>As the overload for one value, and keeps the outer bounds stored with the block in force then.</summary>
    public static void KeepUnchanged(
        List<TargetRangeEntry> entries, IReadOnlyList<TargetEntryInput> typed, List<TargetRangeEntry>? stored, string glucoseUnits)
    {
        if (stored is null)
            return;
        foreach (var entry in entries)
        {
            var sent = typed.First(e => e.Time == entry.Time);
            var same = stored.FirstOrDefault(e => e.Time == entry.Time);
            entry.Low = Kept(entry.Low, sent.Low!.Value, same?.Low, glucoseUnits);
            entry.High = Kept(entry.High, sent.High!.Value, same?.High, glucoseUnits);
            if (!ScheduleEntryTime.TryEntryAt(
                    stored, ScheduleEntryTime.SecondsOf(entry.TimeAsSeconds, entry.Time),
                    e => ScheduleEntryTime.SecondsOf(e.TimeAsSeconds, e.Time), out var inForce))
                continue;
            entry.VeryLow = inForce.VeryLow;
            entry.TightLow = inForce.TightLow;
            entry.TightHigh = inForce.TightHigh;
            entry.VeryHigh = inForce.VeryHigh;
        }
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
