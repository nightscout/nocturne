using Nocturne.API.Services.Platform;
using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Treatments;

/// <inheritdoc cref="IMealReadService" />
public sealed class MealReadService : IMealReadService
{
    private readonly ICarbIntakeRepository _carbIntakes;
    private readonly IBolusRepository _boluses;
    private readonly ITempBasalRepository _tempBasals;
    private readonly ITreatmentFoodService _treatmentFoods;
    private readonly IConnectorFoodEntryRepository _connectorEntries;
    private readonly DemoReadScope _demoData;
    private readonly TimeProvider _time;

    public MealReadService(
        ICarbIntakeRepository carbIntakes,
        IBolusRepository boluses,
        ITempBasalRepository tempBasals,
        ITreatmentFoodService treatmentFoods,
        IConnectorFoodEntryRepository connectorEntries,
        DemoReadScope demoData,
        TimeProvider time)
    {
        _carbIntakes = carbIntakes;
        _boluses = boluses;
        _tempBasals = tempBasals;
        _treatmentFoods = treatmentFoods;
        _connectorEntries = connectorEntries;
        _demoData = demoData;
        _time = time;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MealEvent>> GetMealsAsync(
        DateTime from, DateTime to, bool? attributed, CancellationToken ct = default)
    {
        var carbIntakes = await _carbIntakes.GetMealCandidatesAsync(from, to, _demoData.ShowsDemoData, ct);
        if (carbIntakes.Count == 0)
            return [];

        var foodEntries = await _treatmentFoods.GetByCarbIntakeIdsAsync(carbIntakes.Select(c => c.Id), ct);
        var foodsByCarbIntake = foodEntries.ToLookup(f => f.CarbIntakeId);
        TreatmentFood.ApplyFoodTypes(carbIntakes, foodsByCarbIntake);
        var entriesByCarbIntake = (await _connectorEntries.GetMatchedToAsync(carbIntakes.Select(c => c.Id).ToList(), ct))
            .ToLookup(e => e.MatchedCarbIntakeId!.Value);

        var correlationIds = carbIntakes
            .Where(c => c.CorrelationId.HasValue)
            .Select(c => c.CorrelationId!.Value)
            .Distinct()
            .ToList();

        var bolusesByCorrelation = (await _boluses.GetByCorrelationIdsAsync(correlationIds, ct))
            .GroupBy(b => b.CorrelationId!.Value)
            .ToDictionary(g => g.Key, g => g.ToArray());
        var extendedByCorrelation = (await _tempBasals.GetExtendedBolusesByCorrelationIdsAsync(correlationIds, ct))
            .ToLookup(t => t.CorrelationId!.Value);

        var events = new List<MealEvent>();

        foreach (var group in carbIntakes.Where(c => c.CorrelationId.HasValue).GroupBy(c => c.CorrelationId!.Value))
        {
            events.Add(BuildEvent(
                group.Key,
                group.ToList(),
                bolusesByCorrelation.TryGetValue(group.Key, out var boluses) ? boluses : [],
                extendedByCorrelation[group.Key],
                foodsByCarbIntake,
                entriesByCarbIntake));
        }

        foreach (var orphan in carbIntakes.Where(c => !c.CorrelationId.HasValue))
            events.Add(BuildEvent(null, [orphan], [], [], foodsByCarbIntake, entriesByCarbIntake));

        var matching = attributed.HasValue
            ? events.Where(e => e.IsAttributed == attributed.Value)
            : events;

        return matching.OrderByDescending(e => e.Timestamp).ToList();
    }

    private MealEvent BuildEvent(
        Guid? correlationId,
        IReadOnlyList<CarbIntake> carbIntakes,
        Bolus[] boluses,
        IEnumerable<TempBasal> extended,
        ILookup<Guid, TreatmentFood> foodsByCarbIntake,
        ILookup<Guid, ConnectorFoodEntry> entriesByCarbIntake)
    {
        var foods = carbIntakes
            .SelectMany(c => foodsByCarbIntake[c.Id])
            .ToArray();

        var nowMills = _time.GetUtcNow().ToUnixTimeMilliseconds();
        var totalCarbs = carbIntakes.Sum(c => c.Carbs);
        var attributedCarbs = (double)foods.Sum(f => f.Carbs);

        var earliestCarb = carbIntakes.Min(c => c.Timestamp);
        var timestamp = boluses.Length > 0
            ? TimeBounds.Earlier(boluses.Min(b => b.Timestamp), earliestCarb)
            : earliestCarb;

        return new MealEvent
        {
            CorrelationId = correlationId,
            Timestamp = timestamp,
            CarbIntakes = carbIntakes.ToArray(),
            Boluses = boluses,
            Foods = foods,
            ConnectorEntries = carbIntakes.SelectMany(c => entriesByCarbIntake[c.Id]).OrderBy(e => e.ConsumedAt).ToArray(),
            TotalCarbs = totalCarbs,
            TotalCarbsIsMinimum = foods.Any(f => f.CarbsUnknown),
            AttributedCarbs = attributedCarbs,
            UnspecifiedCarbs = totalCarbs - attributedCarbs,
            TotalInsulin = boluses.Sum(b => BolusDelivery.GivenBy(b, nowMills).Insulin) + extended.Sum(e => GivenBy(e, nowMills)),
            IsAttributed = foods.Length > 0,
        };
    }

    /// <summary>The units an extended bolus given beside the basal has given by <paramref name="nowMills"/>.</summary>
    private static double GivenBy(TempBasal extended, long nowMills) =>
        extended.ExtendedBolusRate is { } rate
            ? rate * Math.Max(0, Math.Min(extended.EndMills ?? nowMills, nowMills) - extended.StartMills) / 3_600_000.0
            : 0;
}
