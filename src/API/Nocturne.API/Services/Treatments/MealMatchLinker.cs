using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Treatments;

/// <inheritdoc cref="IMealMatchLinker"/>
internal class MealMatchLinker(
    IConnectorFoodEntryRepository foodEntryRepository,
    ICarbIntakeRepository carbIntakeRepository,
    ITreatmentFoodRepository lines,
    ILogger<MealMatchLinker> logger,
    V4TreatmentChanges? changes = null,
    ServedRowChanges? rows = null
) : IMealMatchLinker
{
    public async Task<AcceptMatchOutcome> LinkAsync(
        Guid foodEntryId,
        Guid carbIntakeId,
        decimal? carbs,
        int timeOffsetMinutes,
        CancellationToken ct = default)
    {
        var foodEntry = await foodEntryRepository.GetByIdAsync(foodEntryId, ct);
        if (foodEntry == null)
        {
            logger.LogWarning("Food entry {FoodEntryId} not found", foodEntryId);
            return AcceptMatchOutcome.NotFound;
        }

        // treatment_foods.carb_intake_id carries no foreign key, so an unknown id here would
        // persist a row no breakdown can ever resolve, and flip the food entry to Matched,
        // so it never resurfaces as a suggestion.
        var carbIntake = await carbIntakeRepository.GetByIdAsync(carbIntakeId, ct);
        if (carbIntake == null)
        {
            logger.LogWarning("Carb intake {CarbIntakeId} not found", carbIntakeId);
            return AcceptMatchOutcome.NotFound;
        }

        var assigned = carbs ?? foodEntry.Carbs;
        var portions = FoodPortions.Scale(foodEntry.Servings, foodEntry.Carbs, assigned);
        var treatmentFood = new TreatmentFood
        {
            Id = foodEntryId,
            CarbIntakeId = carbIntakeId,
            FoodId = foodEntry.FoodId,
            Portions = portions,
            Carbs = assigned ?? 0,
            CarbsUnknown = assigned is null,
            TimeOffsetMinutes = timeOffsetMinutes,
            Note = foodEntry.FoodId is null ? foodEntry.FoodName : null,
            FoodName = foodEntry.FoodName ?? foodEntry.MealName,
            CarbsPerPortion = portions > 0 ? assigned / portions : null,
        };

        // The line has the id of the entry, so the carbs of an earlier match lose it.
        var had = await lines.GetCarbIntakeOfLineAsync(foodEntryId, ct);
        Guid[] told = had is { } former && former != carbIntakeId ? [carbIntakeId, former] : [carbIntakeId];
        Task<AcceptMatchOutcome> AcceptAsync() => foodEntryRepository.AcceptMatchAsync(foodEntryId, treatmentFood, ct);
        var outcome = rows is null
            ? await AcceptAsync()
            : await rows.AnnounceAsync(
                () => Task.FromResult<IReadOnlyCollection<StoredTreatmentRow>>([.. told.Select(id => new StoredTreatmentRow(typeof(CarbIntake), id))]),
                AcceptAsync, ct);

        if (outcome == AcceptMatchOutcome.Linked && changes is not null)
        {
            changes.FoodsWritten(carbIntakeId);
            await changes.SendFoodsAsync(told);
        }

        logger.LogInformation(
            "Accepted meal match for food entry {FoodEntryId} and carb intake {CarbIntakeId}: {Outcome}",
            foodEntryId,
            carbIntakeId,
            outcome);
        return outcome;
    }
}
