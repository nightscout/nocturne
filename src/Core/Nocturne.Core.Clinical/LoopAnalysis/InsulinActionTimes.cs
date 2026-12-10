using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Models;
using Nocturne.Core.Models.LoopAnalysis;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.LoopAnalysis;

/// <summary>
/// The DIA a range's insulin on board was read with: per record, the one
/// <see cref="IobCalculator.CurveDia"/> gives it, so the facts cannot drift from the calculation.
/// </summary>
public static class InsulinActionTimes
{
    /// <summary>
    /// What <see cref="IobCalculator.CurveDia"/> runs a record's curve for whatever the settings say,
    /// or null where the record carries no DIA of its own and so takes the settings' DIA in force.
    /// </summary>
    public static double? OwnDia(TreatmentInsulinContext? context) => IobCalculator.CurveDia(context, profileDia: null);

    /// <param name="boluses">Bolus records; those with insulin delivered in <c>[from, to)</c> are counted.</param>
    /// <param name="tempBasals">Temp basal records; those starting in <c>[from, to)</c> are counted.</param>
    /// <param name="ticks">The IOB ticks read; those in <c>[from, to)</c> with a value say where IOB came from.</param>
    public static SettingsEvidenceInsulinAction Of(
        IEnumerable<(long Mills, double Units, TreatmentInsulinContext? Context)> boluses,
        IEnumerable<(long StartMills, TreatmentInsulinContext? Context)> tempBasals,
        IEnumerable<IobCobTick> ticks,
        TherapyTimeline timeline,
        long from,
        long to,
        TimeZoneInfo zone)
    {
        var bolusDias = boluses
            .Where(b => b.Units > 0 && b.Mills >= from && b.Mills < to)
            .Select(b => OwnDia(b.Context))
            .ToList();
        var tempDias = tempBasals
            .Where(t => t.StartMills >= from && t.StartMills < to)
            .Select(t => OwnDia(t.Context))
            .ToList();
        var stood = ticks.Where(t => t.Mills >= from && t.Mills < to && t.Iob is not null).ToList();

        return new SettingsEvidenceInsulinAction
        {
            DeviceIob = stood.Any(t => t.IobSource == IobCobSource.Device),
            CalculatedIob = stood.Any(t => t.IobSource == IobCobSource.Calculated),
            OwnDias =
            [
                .. bolusDias.OfType<double>().Select(h => (Hours: h, Bolus: true))
                    .Concat(tempDias.OfType<double>().Select(h => (Hours: h, Bolus: false)))
                    .GroupBy(r => r.Hours)
                    .OrderBy(g => g.Key)
                    .Select(g => new SettingsEvidenceOwnDia
                    {
                        Hours = g.Key,
                        Boluses = g.Count(r => r.Bolus),
                        TempBasals = g.Count(r => !r.Bolus),
                    }),
            ],
            SettingsDiaBoluses = bolusDias.Count(h => h is null),
            SettingsDiaTempBasals = tempDias.Count(h => h is null),
            SettingsDias = SettingsDias(timeline, from, to, zone),
        };
    }

    /// <summary>
    /// The DIA of each <see cref="TherapySegment"/> of <paramref name="timeline"/> over
    /// <c>[from, to)</c>, neighbouring segments with the same DIA joined: the profile history, not
    /// only the profile now.
    /// </summary>
    public static List<SettingsEvidenceDiaSpan> SettingsDias(TherapyTimeline timeline, long from, long to, TimeZoneInfo zone)
    {
        var spans = new List<(long From, long To, double? Hours)>();
        foreach (var segment in timeline.Segments)
        {
            var start = Math.Max(segment.StartMills, from);
            var end = Math.Min(segment.EndMills, to);
            if (end <= start)
                continue;
            var hours = segment.Snapshot.Dia;
            if (spans.Count > 0 && spans[^1].Hours == hours && spans[^1].To == start)
                spans[^1] = spans[^1] with { To = end };
            else
                spans.Add((start, end, hours));
        }
        return [.. spans.Select(s =>
        {
            var (fromDate, fromTime) = LocalSlotBinning.DayInReview(s.From, zone);
            var (toDate, toTime) = LocalSlotBinning.DayInReview(s.To, zone);
            return new SettingsEvidenceDiaSpan
            {
                From = s.From.ToUtcDateTime(),
                To = s.To.ToUtcDateTime(),
                FromDate = fromDate,
                FromTime = fromTime,
                ToDate = toDate,
                ToTime = toTime,
                Hours = s.Hours,
            };
        })];
    }
}
