using Nocturne.Core.Models.LoopAnalysis;

namespace Nocturne.Core.Clinical.LoopAnalysis;

/// <summary>
/// <see cref="RecurringEventKind.LowAfterDose"/>: a low that starts within <see cref="LookbackMs"/>
/// of a manual bolus given at least <see cref="BolusBeforeLowMs"/> before it, or of an unannounced
/// rise at least <see cref="RiseBeforeLowMs"/> before it that had a manual bolus or at least
/// <see cref="RiseAutomaticBolusUnits"/> of automatic boluses
/// (<see cref="RecurringEventsContext.DosesOf"/>), with no carbs from <see cref="CarbsAfterDoseMs"/>
/// after the dose to the low.
/// </summary>
/// <remarks>
/// The cause is the latest dose: of manual boluses the last before the low, so a correction after a
/// meal bolus is the cause, and a rise only when no manual bolus came after its own. A rise's dose is
/// its manual bolus, or its start where it had automatic boluses only. A manual bolus with carbs from
/// <see cref="MealBolusCarbsBeforeMs"/> before it to <see cref="MealBolusCarbsAfterMs"/> after it is a
/// meal bolus; one without that is a rise's bolus is a bolus before a rise; any other is a correction.
/// </remarks>
public static class LowAfterDoseDetector
{
    /// <summary>A rapid-acting dose has done most of its work four hours after it.</summary>
    public const long LookbackMs = 4 * LocalSlotBinning.HourMs;

    /// <summary>A bolus right before a low did not cause it: glucose was already falling into it.</summary>
    public const long BolusBeforeLowMs = 15 * LocalSlotBinning.MinuteMs;

    /// <summary>A rise needs time to peak and come back down before its insulin can take glucose low.</summary>
    public const long RiseBeforeLowMs = 30 * LocalSlotBinning.MinuteMs;

    /// <summary>The automatic boluses after a rise that count as a dose: a few small ones are the loop's ordinary answer to drift.</summary>
    public const double RiseAutomaticBolusUnits = 1;

    /// <summary>Carbs this soon after a dose are the meal it was for; later ones would have offset it.</summary>
    public const long CarbsAfterDoseMs = 15 * LocalSlotBinning.MinuteMs;

    public const long MealBolusCarbsBeforeMs = 30 * LocalSlotBinning.MinuteMs;

    public const long MealBolusCarbsAfterMs = 15 * LocalSlotBinning.MinuteMs;

    internal static Detection Detect(RecurringEventsContext c)
    {
        var found = new List<Found>();
        var causes = new List<LowAfterDoseCause>();
        foreach (var low in c.Lows)
        {
            if (!c.Counts(low.Start))
                continue;
            var windowStart = low.Start - LookbackMs;
            var bolus = c.LastManualBolus(windowStart, low.Start - BolusBeforeLowMs);
            var rise = LastDosedRise(c, windowStart, low.Start - RiseBeforeLowMs, low.Start);

            LowAfterDoseCause cause;
            long doseAt;
            if (rise is { } r && (bolus is not { } later || later.Mills <= r.Mills + RecurringEventsCalculator.RiseBolusAfterMs))
            {
                cause = r.Doses.Bolus is null ? LowAfterDoseCause.AutomaticBolusesAfterRise : LowAfterDoseCause.BolusBeforeRise;
                doseAt = r.Doses.Bolus?.Mills ?? r.Mills;
            }
            else if (bolus is { } dose)
            {
                cause = c.AnyCarbs(dose.Mills - MealBolusCarbsBeforeMs, dose.Mills + MealBolusCarbsAfterMs)
                    ? LowAfterDoseCause.MealBolus
                    : IsRiseBolus(c, dose) ? LowAfterDoseCause.BolusBeforeRise : LowAfterDoseCause.CorrectionBolus;
                doseAt = dose.Mills;
            }
            else
            {
                continue;
            }

            if (c.AnyCarbs(doseAt + CarbsAfterDoseMs, low.Start))
                continue;

            var occurrence = c.Occurrence(low.Start);
            occurrence.Cause = cause;
            occurrence.HoursAfterDose = SlotSummary.Round((low.Start - doseAt) / (double)LocalSlotBinning.HourMs);
            occurrence.Nadir = SlotSummary.Round(low.Extreme.Mgdl);
            occurrence.NadirOutsideSensorRange = low.Extreme.OutsideSensorRange;
            occurrence.Minutes = SlotSummary.Round(low.Minutes);
            found.Add(new Found(low.Start, occurrence));
            causes.Add(cause);
        }

        return new Detection(
            found,
            RecurringEventBreakdowns.ByKey(RecurringEventBreakdownKind.Cause, causes, found.Count, static (b, k) => b.Cause = k));
    }

    private readonly record struct DosedRise(long Mills, RiseDoses Doses);

    /// <summary>
    /// The last rise in <c>[from, to]</c> with a manual bolus or <see cref="RiseAutomaticBolusUnits"/> of
    /// automatic boluses before <paramref name="lowStart"/>: one given after the low began did not cause it.
    /// </summary>
    private static DosedRise? LastDosedRise(RecurringEventsContext c, long from, long to, long lowStart)
    {
        for (var i = SortedSearch.FirstEndingAfter(c.Rises, to, static m => m) - 1; i >= 0 && c.Rises[i] >= from; i--)
        {
            var doses = c.DosesOf(c.Rises[i], until: lowStart - 1);
            if (doses.Bolus is not null || doses.AutomaticUnits >= RiseAutomaticBolusUnits)
                return new DosedRise(c.Rises[i], doses);
        }
        return null;
    }

    /// <summary>Whether <paramref name="dose"/> is the manual bolus of a rise that follows it.</summary>
    private static bool IsRiseBolus(RecurringEventsContext c, InsulinDose dose)
    {
        for (var i = SortedSearch.FirstEndingAfter(c.Rises, dose.Mills - RecurringEventsCalculator.RiseBolusAfterMs - 1, static m => m);
             i < c.Rises.Count && c.Rises[i] <= dose.Mills + RecurringEventsCalculator.RiseBolusBeforeMs;
             i++)
        {
            if (c.DosesOf(c.Rises[i]).Bolus == dose)
                return true;
        }
        return false;
    }
}
