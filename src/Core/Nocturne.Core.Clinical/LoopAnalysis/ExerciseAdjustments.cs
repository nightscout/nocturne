using System.Text.Json;
using Nocturne.Core.Clinical.Schedules;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Core.Models.LoopAnalysis;

namespace Nocturne.Core.Clinical.LoopAnalysis;

/// <summary>A temporary target or override span read as <see cref="AdjustmentIdentity"/>.</summary>
/// <param name="Identity">
/// The span's identity: its preset or reason name, or its values when it has none or has one of
/// <see cref="AdjustmentIdentity.DefaultNames"/>.
/// </param>
/// <param name="Values">
/// The span's values as an identity by values, whatever its name: the values a named one ran with.
/// </param>
/// <param name="Interval">When the span ran, in Unix milliseconds.</param>
public sealed record AdjustmentReading(AdjustmentIdentity Identity, AdjustmentIdentity Values, MillsInterval Interval);

/// <summary>Every use of one <see cref="AdjustmentIdentity"/>.</summary>
/// <param name="Identity">The identity every use shares.</param>
/// <param name="Uses">
/// Separate times it ran. Spans of one identity that overlap or touch are one use: Loop records one
/// override twice, as a treatment and in its device status.
/// </param>
/// <param name="DurationMs">The time it ran, each instant once.</param>
/// <param name="LastStartMills">When the use that started last began, in Unix milliseconds.</param>
/// <param name="LastValues">The values of the use that started last.</param>
public sealed record AdjustmentUse(
    AdjustmentIdentity Identity, int Uses, long DurationMs, long LastStartMills, AdjustmentIdentity LastValues);

/// <summary>
/// The temporary targets and overrides that count as exercise, whether the person marked them or an
/// override's name does, and how the Loop Analysis exercise intervals (<see cref="LoopAnalysisMaskSources.Exercise"/>) take them in.
/// </summary>
public static class ExerciseAdjustments
{
    /// <summary>The lowest target, in mg/dL, of a temporary target the picker ticks before the person saves.</summary>
    public const int RaisedTargetMgdl = 110;

    /// <summary>An override at this insulin percentage leaves insulin as it is.</summary>
    public const int FullInsulinPercent = 100;

    /// <summary>
    /// Names of a temporary target set to treat a low, as AAPS names its "Hypo" target. Its raised
    /// target is not exercise, so the picker never ticks it.
    /// </summary>
    public static readonly IReadOnlySet<string> HypoNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "Hypo",
        "Hypoglycemia",
    };

    /// <summary>
    /// <paramref name="span"/> as an identity, or null for a span that is neither a running temporary
    /// target nor an override, or that ends where it starts. A span still open ends at
    /// <paramref name="openEnd"/>.
    /// </summary>
    /// <remarks>
    /// The name is the first of the metadata's <c>name</c> (a device status override), <c>reason</c>
    /// (a treatment) and <c>reasonDisplay</c>, else a state that is not one of the category's own
    /// states. A temporary target's range is <c>targetBottom</c> to <c>targetTop</c> in the units
    /// <see cref="TemporaryTargetUnits"/> reads them in; an override's is its <c>correctionRange</c>,
    /// its device status <c>currentCorrectionRange</c>, else the same target fields, and its insulin
    /// percentage is <see cref="StateSpanMetadataExtensions.OverrideScaleFactor"/>.
    /// </remarks>
    public static AdjustmentReading? Read(StateSpan span, long openEnd) =>
        Read(span, new MillsInterval(span.StartMills, span.EndMills ?? openEnd));

    private static AdjustmentReading? Read(StateSpan span, MillsInterval interval)
    {
        if (interval.End <= interval.Start)
            return null;

        var metadata = span.Metadata;
        switch (span.Category)
        {
            case StateSpanCategory.TemporaryTarget when !TemporaryTargetStates.IsCancelled(span.State):
            {
                var (low, high) = Mgdl(metadata.TryReadDecimal("targetBottom"), metadata.TryReadDecimal("targetTop"), metadata.TryReadString("units"));
                return Reading(AdjustmentKind.TemporaryTarget, Name(span, Enum.GetNames<TemporaryTargetState>()), low, high, null, interval);
            }
            case StateSpanCategory.Override:
            {
                var (bottom, top) = Range(metadata, "correctionRange")
                    ?? (metadata.TryReadDecimal("currentCorrectionRange.minValue"), metadata.TryReadDecimal("currentCorrectionRange.maxValue"));
                if (bottom is null && top is null)
                    (bottom, top) = (metadata.TryReadDecimal("targetBottom"), metadata.TryReadDecimal("targetTop"));
                var (low, high) = Mgdl(bottom, top, metadata.TryReadString("units"));
                var percent = (metadata ?? new Dictionary<string, object>()).OverrideScaleFactor() * 100m;
                return Reading(AdjustmentKind.Override, Name(span, Enum.GetNames<OverrideState>()), low, high, percent, interval);
            }
            default:
                return null;
        }
    }

    /// <summary>A Loop override preset as an identity, as <see cref="Read(StateSpan, long)"/> would read a span it ran as.</summary>
    public static AdjustmentIdentity Preset(LoopOverridePreset preset, out AdjustmentIdentity values)
    {
        var (low, high) = Mgdl(
            Decimal(preset.TargetRange?.MinValue), Decimal(preset.TargetRange?.MaxValue), null);
        var percent = (Decimal(preset.InsulinNeedsScaleFactor) ?? 1m) * 100m;
        values = AdjustmentIdentity.Create(AdjustmentKind.Override, null, low, high, percent);
        return AdjustmentIdentity.Create(AdjustmentKind.Override, preset.Name, low, high, percent);
    }

    /// <summary>
    /// Whether the picker ticks <paramref name="identity"/>, which ran with <paramref name="values"/>,
    /// before the person saves a choice: a temporary target whose whole range is at or above
    /// <see cref="RaisedTargetMgdl"/>, or an override with insulin below <see cref="FullInsulinPercent"/>,
    /// and never one named in <see cref="HypoNames"/>.
    /// </summary>
    public static bool IsSuggested(AdjustmentIdentity identity, AdjustmentIdentity values) =>
        !(identity.Name is { } name && HypoNames.Contains(name))
        && values.Kind switch
        {
            AdjustmentKind.TemporaryTarget => values.TargetLowMgdl >= RaisedTargetMgdl,
            AdjustmentKind.Override => values.InsulinPercent < FullInsulinPercent,
            _ => false,
        };

    /// <summary>
    /// Whether <paramref name="identity"/> is an override whose name matches
    /// <see cref="ExerciseKeywords"/>. A temporary target never is, and neither is an override
    /// identified by its values.
    /// </summary>
    public static bool NamedLikeExercise(AdjustmentIdentity identity) =>
        identity.Kind == AdjustmentKind.Override && ExerciseKeywords.Matches(identity.Name);

    /// <summary>
    /// Whether Loop Analysis counts <paramref name="identity"/> as exercise: the tenant ticked it, or it
    /// is named like exercise (<see cref="NamedLikeExercise"/>) and the tenant did not opt it out.
    /// </summary>
    public static bool CountsAsExercise(AdjustmentIdentity identity, ExerciseMarks marks) =>
        marks.Marked.Contains(identity) || (NamedLikeExercise(identity) && !marks.NotExercise.Contains(identity));

    /// <summary>
    /// <see cref="Read(StateSpan, long)"/> of each of <paramref name="spans"/>. A temporary target ran as
    /// <see cref="TemporaryTargetRuns"/> says, and an override still open ends at the start of the next one.
    /// What nothing ended ends at <paramref name="openEnd"/>.
    /// </summary>
    /// <remarks>
    /// The store ends an open override when a later one arrives, but one from before that rule, or one
    /// whose successor came in out of order, can still be stored open. Read without a range, every such
    /// span would run to now. Loop's two records of one
    /// override (<see cref="StateSpanMetadataExtensions.IsSameOverrideAs"/>) do not end each other, as
    /// the store treats them.
    /// </remarks>
    public static List<AdjustmentReading> ReadAll(IEnumerable<StateSpan> spans, long openEnd)
    {
        var readings = new List<AdjustmentReading>();
        foreach (var category in spans.GroupBy(s => s.Category))
        {
            if (category.Key == StateSpanCategory.TemporaryTarget)
            {
                readings.AddRange(TemporaryTargetRuns.Of(category)
                    .Select(run => Read(run.Span, new MillsInterval(run.Span.StartMills, run.EndMills ?? openEnd)))
                    .OfType<AdjustmentReading>());
                continue;
            }

            var ordered = category.OrderBy(s => s.StartMills).ToList();
            for (var i = 0; i < ordered.Count; i++)
            {
                var span = ordered[i];
                var end = openEnd;
                if (span.EndMills is null)
                {
                    for (var j = i + 1; j < ordered.Count; j++)
                    {
                        var later = ordered[j];
                        if (later.StartMills <= span.StartMills
                            || (category.Key == StateSpanCategory.Override && span.Metadata.IsSameOverrideAs(later.Metadata)))
                            continue;
                        end = Math.Min(end, later.StartMills);
                        break;
                    }
                }
                if (Read(span, end) is { } reading)
                    readings.Add(reading);
            }
        }
        return readings;
    }

    /// <summary>Every identity among <paramref name="readings"/> with its uses, most used first.</summary>
    public static List<AdjustmentUse> Uses(IEnumerable<AdjustmentReading> readings) =>
    [
        .. readings
            .GroupBy(r => r.Identity)
            .Select(group =>
            {
                var ordered = group.OrderBy(r => r.Interval.Start).ToList();
                var uses = 0;
                long duration = 0;
                long end = long.MinValue;
                long start = 0;
                foreach (var reading in ordered)
                {
                    if (uses == 0 || reading.Interval.Start > end)
                    {
                        if (uses > 0)
                            duration += end - start;
                        uses++;
                        start = reading.Interval.Start;
                        end = reading.Interval.End;
                    }
                    else
                    {
                        end = Math.Max(end, reading.Interval.End);
                    }
                }
                duration += end - start;
                var last = ordered[^1];
                return new AdjustmentUse(group.Key, uses, duration, last.Interval.Start, last.Values);
            })
            .OrderByDescending(u => u.Uses)
            .ThenByDescending(u => u.LastStartMills),
    ];

    /// <summary>
    /// <see cref="LoopAnalysisMaskSources.Exercise"/>: the Exercise spans, and the temporary targets and
    /// overrides that count as exercise (<see cref="CountsAsExercise"/>). Intervals that overlap or touch
    /// a counted one become one interval, so one session recorded both ways is one exercise start;
    /// Exercise spans that meet no counted one stay as they are. With none counted this is
    /// <paramref name="exercise"/> itself.
    /// </summary>
    public static IReadOnlyList<MillsInterval> Exercise(
        IReadOnlyList<MillsInterval> exercise, IReadOnlyList<MillsInterval> marked)
    {
        if (marked.Count == 0)
            return exercise;

        var all = exercise.Select(i => (Interval: i, Marked: false))
            .Concat(marked.Select(i => (Interval: i, Marked: true)))
            .OrderBy(x => x.Interval.Start)
            .ToList();
        var result = new List<MillsInterval>();
        var component = new List<(MillsInterval Interval, bool Marked)>();
        var end = long.MinValue;
        foreach (var item in all)
        {
            if (component.Count > 0 && item.Interval.Start > end)
                Flush();
            component.Add(item);
            end = Math.Max(end, item.Interval.End);
        }
        Flush();
        return result;

        void Flush()
        {
            if (component.Any(c => c.Marked))
                result.Add(new MillsInterval(component[0].Interval.Start, component.Max(c => c.Interval.End)));
            else
                result.AddRange(component.Select(c => c.Interval));
            component.Clear();
        }
    }

    private static AdjustmentReading Reading(
        AdjustmentKind kind, string? name, decimal? low, decimal? high, decimal? percent, MillsInterval interval) =>
        new(AdjustmentIdentity.Create(kind, name, low, high, percent),
            AdjustmentIdentity.Create(kind, null, low, high, percent),
            interval);

    private static string? Name(StateSpan span, string[] ownStates)
    {
        var metadata = span.Metadata;
        foreach (var key in (string[])["name", "reason", "reasonDisplay"])
        {
            if (metadata.TryReadString(key) is { } value && AdjustmentIdentity.PresetName(value) is not null)
                return value;
        }
        return span.State is { Length: > 0 } state && !ownStates.Contains(state, StringComparer.OrdinalIgnoreCase)
            ? state
            : null;
    }

    private static (decimal? Low, decimal? High) Mgdl(decimal? low, decimal? high, string? units) =>
        TemporaryTargetUnits.IsMmol((double?)high, (double?)low, units)
            ? (low * GlucoseConstants.MgdlPerMmolDecimal, high * GlucoseConstants.MgdlPerMmolDecimal)
            : (low, high);

    /// <summary>A two-number range uploaded as a JSON array, Loop's <c>correctionRange</c>.</summary>
    private static (decimal? Low, decimal? High)? Range(IDictionary<string, object>? metadata, string key)
    {
        if (metadata is null || !metadata.TryGetValue(key, out var value))
            return null;
        var numbers = value switch
        {
            JsonElement { ValueKind: JsonValueKind.Array } array => array.EnumerateArray()
                .Select(e => e.ValueKind == JsonValueKind.Number && e.TryGetDecimal(out var d) ? d : (decimal?)null)
                .ToList(),
            IEnumerable<decimal> list => list.Select(d => (decimal?)d).ToList(),
            IEnumerable<double> list => list.Select(d => double.IsFinite(d) ? d.ToDecimal() : (decimal?)null).ToList(),
            _ => null,
        };
        return numbers is [{ } low, { } high] ? (low, high) : null;
    }

    private static decimal? Decimal(double? value) =>
        value is { } v && double.IsFinite(v) ? v.ToDecimal() : null;
}
