using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Analytics;

/// <summary>
/// <see cref="IStatisticsService.CalculatePunchCard"/> and the records it was computed from.
/// </summary>
public sealed record PunchCardRead(
    PunchCardResponse Card,
    List<SensorGlucose> Glucose,
    InsulinRecords Insulin,
    List<CarbIntake> Carbs)
{
    /// <summary>The insulin and carb records read; zero when the caller asked for none.</summary>
    public int TreatmentRecordCount =>
        Insulin.ManualBoluses.Count + Insulin.AlgorithmBoluses.Count + Insulin.TempBasals.Count
        + Insulin.BasalInjections.Count + Carbs.Count;
}

/// <summary>
/// Reads the canonical glucose and, where the caller may see them, the insulin and carb records of a
/// span of the tenant's calendar days (<see cref="StatisticsService.PunchCardRange"/>) in one batch,
/// and runs <see cref="IStatisticsService.CalculatePunchCard"/> over them, the basal schedule counted for the time no
/// delivery covers (<see cref="InsulinDeliveryReader.ScheduledBasalFillUnlessInjectedAsync"/>).
/// </summary>
public sealed class PunchCardReader(
    ISensorGlucoseRepository sensorGlucoseRepository,
    ICarbIntakeRepository carbIntakeRepository,
    InsulinDeliveryReader insulinDelivery,
    IStatisticsService statisticsService,
    TimeProvider timeProvider)
{
    /// <param name="treatments">
    /// False for a caller that may not see insulin or carbs: none is read, and every carb, insulin and
    /// ratio figure of the card is zero.
    /// </param>
    /// <param name="startDate">First local day of the card.</param>
    /// <param name="endDate">Last local day of the card, inclusive.</param>
    /// <param name="timeZone">The tenant zone that bounds each day.</param>
    /// <param name="ct">Cancels the reads.</param>
    public async Task<PunchCardRead> ReadAsync(
        DateOnly startDate, DateOnly endDate, TimeZoneInfo timeZone, bool treatments, CancellationToken ct)
    {
        var (startUtc, endUtc) = StatisticsService.PunchCardRange(startDate, endDate, timeZone);

        var glucoseTask = RangeAnalyticsReader.ReadGlucoseAsync(sensorGlucoseRepository, startUtc, endUtc, ct);
        var carbTask = treatments
            ? carbIntakeRepository.GetAsync(startUtc, endUtc, null, null, int.MaxValue, descending: false, ct: ct)
            : Task.FromResult(Enumerable.Empty<CarbIntake>());

        var insulin = treatments
            ? await insulinDelivery.ReadRecordsAsync(startUtc, endUtc, ct, glucoseTask, carbTask)
            : new InsulinRecords([], [], [], PumpSuspensions.None, []);

        var glucose = (await glucoseTask).ToList();
        var carbs = (await carbTask).ToList();

        var fill = treatments
            ? await insulinDelivery.ScheduledBasalFillUnlessInjectedAsync(
                insulin.TempBasals, insulin.AlgorithmBoluses, insulin.Suspensions, startUtc, endUtc, insulin.BasalInjections, ct)
            : ScheduledBasalFill.None;

        var card = statisticsService.CalculatePunchCard(
            glucose,
            insulin.ManualBoluses,
            insulin.AlgorithmBoluses,
            carbs,
            [.. insulin.TempBasals, .. fill.Pieces],
            insulin.Suspensions,
            insulin.BasalInjections,
            startDate,
            endDate,
            timeZone,
            timeProvider.GetUtcNow(),
            ct);
        card.IsBasalEstimated = fill.Uncounted;

        return new PunchCardRead(card, glucose, insulin, carbs);
    }
}
