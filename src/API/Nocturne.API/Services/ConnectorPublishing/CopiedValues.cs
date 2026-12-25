using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.ConnectorPublishing;

/// <summary>
/// How a stored copy takes the values its source now has. Only what the record measures or says is taken. Its links, the
/// insulin it was given with and its provenance were settled here when it was stored, and the source's name rows this
/// store does not have.
/// </summary>
internal static class CopiedValues
{
    /// <returns>Whether <paramref name="stored"/> changed.</returns>
    public static bool Take<T>(T stored, T served) where T : IV4Record =>
        (stored, served) switch
        {
            (Bolus to, Bolus from) => StoredRedate.Record(to, from) | Bolus(to, from),
            (CarbIntake to, CarbIntake from) => StoredRedate.Record(to, from) | CarbIntake(to, from),
            (BGCheck to, BGCheck from) => StoredRedate.Record(to, from) | BGCheck(to, from),
            (DeviceEvent to, DeviceEvent from) => StoredRedate.Record(to, from) | DeviceEvent(to, from),
            (BasalInjection to, BasalInjection from) => StoredRedate.Record(to, from) | BasalInjection(to, from),
            (Note to, Note from) => StoredRedate.Record(to, from) | Note(to, from),
            (SensorGlucose to, SensorGlucose from) => StoredRedate.Record(to, from) | SensorGlucose(to, from),
            (BolusCalculation to, BolusCalculation from) => StoredRedate.Record(to, from) | BolusCalculation(to, from),
            (TempBasal to, TempBasal from) => TempBasal(to, from),
            _ => throw new NotSupportedException($"No connector corrects {typeof(T).Name}."),
        };

    private static bool Bolus(Bolus to, Bolus from)
    {
        var before = Of(to);
        (to.Insulin, to.Programmed, to.Delivered, to.BolusType) = (from.Insulin, from.Programmed, from.Delivered, from.BolusType);
        (to.Duration, to.ImmediateInsulin, to.Unabsorbed) = (from.Duration, from.ImmediateInsulin, from.Unabsorbed);
        return before != Of(to);

        static ValueKey Of(Bolus b) =>
            new((b.Insulin, b.Programmed, b.Delivered, b.BolusType, b.Duration, b.ImmediateInsulin, b.Unabsorbed));
    }

    private static bool CarbIntake(CarbIntake to, CarbIntake from)
    {
        var before = Of(to);
        (to.Carbs, to.CarbTime, to.AbsorptionTime) = (from.Carbs, from.CarbTime, from.AbsorptionTime);
        (to.FatGrams, to.ProteinGrams, to.FoodType) = (from.FatGrams, from.ProteinGrams, from.FoodType);
        return before != Of(to);

        static ValueKey Of(CarbIntake c) =>
            new((c.Carbs, c.CarbTime, c.AbsorptionTime, c.FatGrams, c.ProteinGrams, c.FoodType));
    }

    private static bool BGCheck(BGCheck to, BGCheck from)
    {
        var before = Of(to);
        (to.Glucose, to.Units, to.GlucoseType) = (from.Glucose, from.Units, from.GlucoseType);
        return before != Of(to);

        static ValueKey Of(BGCheck c) => new((c.Glucose, c.Units, c.GlucoseType));
    }

    private static bool DeviceEvent(DeviceEvent to, DeviceEvent from)
    {
        var before = Of(to);
        (to.EventType, to.Notes) = (from.EventType, from.Notes);
        return before != Of(to);

        static ValueKey Of(DeviceEvent e) => new((e.EventType, e.Notes));
    }

    private static bool BasalInjection(BasalInjection to, BasalInjection from)
    {
        var before = Of(to);
        (to.Units, to.Notes) = (from.Units, from.Notes);
        return before != Of(to);

        static ValueKey Of(BasalInjection i) => new((i.Units, i.Notes));
    }

    private static bool Note(Note to, Note from)
    {
        var before = Of(to);
        (to.Text, to.EventType, to.IsAnnouncement) = (from.Text, from.EventType, from.IsAnnouncement);
        return before != Of(to);

        static ValueKey Of(Note n) => new((n.Text, n.EventType, n.IsAnnouncement));
    }

    /// <remarks>
    /// The smoothed value of a reading follows the connector's own setting (<see cref="SensorGlucose.GlucoseProcessing"/>),
    /// so it moves with the reading only where it repeats it.
    /// </remarks>
    private static bool SensorGlucose(SensorGlucose to, SensorGlucose from)
    {
        if (to.Mgdl == from.Mgdl)
            return false;

        if (to.SmoothedMgdl == to.Mgdl)
            to.SmoothedMgdl = from.Mgdl;
        if (to.UnsmoothedMgdl == to.Mgdl)
            to.UnsmoothedMgdl = from.Mgdl;
        (to.Mgdl, to.Direction, to.TrendRate, to.Delta) = (from.Mgdl, from.Direction, from.TrendRate, from.Delta);
        return true;
    }

    private static bool BolusCalculation(BolusCalculation to, BolusCalculation from)
    {
        var before = Of(to);
        (to.BloodGlucoseInput, to.CarbInput, to.InsulinOnBoard) = (from.BloodGlucoseInput, from.CarbInput, from.InsulinOnBoard);
        (to.InsulinRecommendation, to.InsulinRecommendationForCorrection, to.InsulinRecommendationForCarbs) =
            (from.InsulinRecommendation, from.InsulinRecommendationForCorrection, from.InsulinRecommendationForCarbs);
        (to.CarbRatio, to.InsulinProgrammed, to.EnteredInsulin) = (from.CarbRatio, from.InsulinProgrammed, from.EnteredInsulin);
        (to.SplitNow, to.SplitExt, to.PreBolus) = (from.SplitNow, from.SplitExt, from.PreBolus);
        return before != Of(to);

        static ValueKey Of(BolusCalculation c) => new((
            c.BloodGlucoseInput, c.CarbInput, c.InsulinOnBoard, c.InsulinRecommendation, c.InsulinRecommendationForCorrection,
            c.InsulinRecommendationForCarbs, c.CarbRatio, c.InsulinProgrammed, c.EnteredInsulin, c.SplitNow, c.SplitExt, c.PreBolus));
    }

    /// <remarks>
    /// The scheduled rate and the origin are judged here, against the schedule and the snapshots this store has. The rate of
    /// an extended bolus beside the basal is that schedule plus its own.
    /// </remarks>
    private static bool TempBasal(TempBasal to, TempBasal from)
    {
        var before = Of(to);
        (to.StartTimestamp, to.EndTimestamp, to.UtcOffset) = (from.StartTimestamp, from.EndTimestamp ?? to.EndTimestamp, from.UtcOffset);
        (to.ExtendedBolusRate, to.Percent) = (from.ExtendedBolusRate, from.Percent);
        to.Rate = from.ExtendedBolusRate is { } extended ? (to.ScheduledRate ?? 0) + extended : from.Rate;
        return before != Of(to);

        static ValueKey Of(TempBasal b) => new((b.StartTimestamp, b.EndTimestamp, b.UtcOffset, b.Rate, b.Percent, b.ExtendedBolusRate));
    }

    private readonly record struct ValueKey(object Values);
}
