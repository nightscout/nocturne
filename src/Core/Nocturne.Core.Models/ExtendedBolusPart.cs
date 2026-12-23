using System.Globalization;
using Nocturne.Core.Constants;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Models;

/// <summary>
/// The part of a Combo Bolus given over time, at <paramref name="Rate"/> U/h for <paramref name="DurationMs"/>. It is
/// stored as a temp basal of its own (<see cref="TempBasal.ExtendedBolusRate"/>), which also keeps the fields that
/// describe it, so v1 and v3 serve them from that one row, whichever record the treatment is served under.
/// </summary>
/// <remarks>
/// AAPS sends an extended bolus as a Combo Bolus with <c>relative</c> (U/h), <c>enteredinsulin</c>, a <c>splitExt</c> of
/// 100 and no <c>insulin</c>. Nightscout's Care Portal sends the part given at once as <c>insulin</c> beside them.
/// </remarks>
public readonly record struct ExtendedBolusPart(double Rate, long DurationMs)
{
    private const string EnteredInsulinKey = "enteredinsulin";
    private const string SplitNowKey = "splitNow";
    private const string SplitExtKey = "splitExt";
    private const string RelativeKey = "relative";
    private const string SentMillisecondsKey = "durationInMilliseconds";
    private const string SentDoseKey = "comboDose";

    /// <summary>The extended part of <paramref name="treatment"/>, or null when it is no Combo Bolus or does not say how much ran for how long.</summary>
    public static ExtendedBolusPart? Of(Treatment treatment)
    {
        if (!IsComboBolus(treatment.EventType)
            || LengthOf(treatment) is not (> 0 and var ms)
            || ms > TempBasal.MaxDuration.TotalMilliseconds)
            return null;

        var hours = ms / 3_600_000.0;
        var rate = treatment.SetRelative is > 0 and var relative
            ? relative
            : treatment.EnteredInsulin * (treatment.SplitExt ?? 100 - (treatment.SplitNow ?? 100)) / 100 / hours;
        return rate is > 0 and var known && double.IsFinite(known) ? new ExtendedBolusPart(known, ms) : null;
    }

    public static bool IsComboBolus(string? eventType) =>
        string.Equals(eventType?.Trim(), TreatmentTypes.ComboBolus, StringComparison.OrdinalIgnoreCase);

    /// <remarks>
    /// AAPS truncates <c>duration</c> to whole minutes beside the exact <c>durationInMilliseconds</c>. An edit can
    /// change the one and echo the other, so the exact one counts only while the two agree.
    /// </remarks>
    private static long LengthOf(Treatment treatment)
    {
        var minutes = treatment.Duration ?? 0;
        return treatment.DurationInMilliseconds is { } exact && (minutes <= 0 || Math.Abs(exact / 60_000.0 - minutes) <= 1)
            ? exact
            : (long)Math.Min(minutes * 60_000, long.MaxValue / 2.0);
    }

    /// <summary><paramref name="record"/> with what <paramref name="treatment"/> says of its extended part.</summary>
    public Dictionary<string, object?>? Keep(Dictionary<string, object?>? record, Treatment treatment)
    {
        record = KeptField.Add(record, EnteredInsulinKey, treatment.EnteredInsulin);
        record = KeptField.Add(record, SplitNowKey, treatment.SplitNow);
        record = KeptField.Add(record, SplitExtKey, treatment.SplitExt);
        record = KeptField.Add(record, RelativeKey, treatment.SetRelative);
        record = KeptField.Add(record, SentMillisecondsKey, treatment.DurationInMilliseconds is null ? null : true);
        return KeptField.Add(record, SentDoseKey, DoseText(treatment.Insulin, Rate, DurationMs));
    }

    /// <summary>
    /// Serves <paramref name="part"/> on <paramref name="treatment"/>, projected from the bolus or carbs beside it, or
    /// from the part itself: as uploaded while both parts are, else worked out from what they are now.
    /// </summary>
    public static void Restore(Treatment treatment, TempBasal part)
    {
        if (part is not { ExtendedBolusRate: { } rate, EndMills: { } end })
            return;

        var kept = part.AdditionalProperties;
        var ms = end - part.StartMills;
        var asUploaded = KeptField.String(kept, SentDoseKey) == DoseText(treatment.Insulin, rate, ms);
        var uploadedMinutes = asUploaded ? TempBasalUploadedFields.UploadedDuration(kept) : null;
        treatment.Duration = uploadedMinutes ?? ms / 60_000.0;
        treatment.DurationIsUploaded = uploadedMinutes is not null;
        treatment.DurationInMilliseconds = KeptField.Bool(kept, SentMillisecondsKey) == true ? ms : null;

        if (asUploaded)
        {
            treatment.EnteredInsulin = KeptField.Double(kept, EnteredInsulinKey);
            treatment.SplitNow = KeptField.Double(kept, SplitNowKey);
            treatment.SplitExt = KeptField.Double(kept, SplitExtKey);
            treatment.Relative = KeptField.Double(kept, RelativeKey);
            return;
        }

        var extended = rate * ms / 3_600_000.0;
        var total = Math.Max(treatment.Insulin ?? 0, 0) + extended;
        treatment.EnteredInsulin = ScaledRounding.Round(total, 3);
        treatment.SplitExt = total > 0 ? ScaledRounding.Round(extended / total * 100, 0) : null;
        treatment.SplitNow = 100 - treatment.SplitExt;
        treatment.Relative = ScaledRounding.Round(rate, 3);
    }

    /// <summary>The dose of <paramref name="part"/> alone, for <see cref="UploadedRest"/>: its rate over the schedule follows the schedule.</summary>
    public static string DoseOf(TempBasal part) => DoseText(null, part.ExtendedBolusRate, part.EndMills - part.StartMills);

    private static string DoseText(double? insulin, double? rate, long? ms) => string.Join(
        '/',
        (insulin ?? 0).ToString("R", CultureInfo.InvariantCulture),
        rate?.ToString("R", CultureInfo.InvariantCulture),
        ms?.ToString(CultureInfo.InvariantCulture));
}
