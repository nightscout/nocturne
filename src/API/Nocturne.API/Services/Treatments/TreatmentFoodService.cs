using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Treatments;

/// <summary>
/// Domain service for food breakdown operations linked to v4 carb intake records.
/// Manages <see cref="TreatmentFood"/> entries that associate specific food items with a
/// <see cref="CarbIntake"/>, including portion, carb grams, and time offset.
/// </summary>
/// <seealso cref="ITreatmentFoodService"/>
public class TreatmentFoodService : ITreatmentFoodService
{
    private readonly ICarbIntakeRepository _carbIntakeRepository;
    private readonly ITreatmentFoodRepository _treatmentFoodRepository;
    private readonly IFoodRepository _foodRepository;
    private readonly ILogger<TreatmentFoodService> _logger;

    public TreatmentFoodService(
        ICarbIntakeRepository carbIntakeRepository,
        ITreatmentFoodRepository treatmentFoodRepository,
        IFoodRepository foodRepository,
        ILogger<TreatmentFoodService> logger
    )
    {
        _carbIntakeRepository = carbIntakeRepository;
        _treatmentFoodRepository = treatmentFoodRepository;
        _foodRepository = foodRepository;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<TreatmentFoodBreakdown?> GetByCarbIntakeIdAsync(
        Guid carbIntakeId,
        CancellationToken cancellationToken = default
    )
    {
        if (await _carbIntakeRepository.GetByIdAsync(carbIntakeId, cancellationToken) is not { } carbIntake)
            return null;

        var entries = await _treatmentFoodRepository.GetByCarbIntakeIdAsync(
            carbIntakeId,
            cancellationToken
        );

        var attributedCarbs = entries.Sum(entry => entry.Carbs);
        var totalCarbs = carbIntake.Carbs.OrUnknown(ValueLimits.Grams)?.ToDecimal();

        return new TreatmentFoodBreakdown
        {
            CarbIntakeId = carbIntake.Id,
            Foods = entries.ToList(),
            IsAttributed = entries.Count > 0,
            AttributedCarbs = attributedCarbs,
            UnspecifiedCarbs = totalCarbs is { } total ? Math.Max(0, total - attributedCarbs) : null,
            ExcessCarbs = totalCarbs is { } eaten ? Math.Max(0, attributedCarbs - eaten) : 0,
        };
    }

    /// <inheritdoc />
    public async Task<IEnumerable<TreatmentFood>> GetByCarbIntakeIdsAsync(
        IEnumerable<Guid> carbIntakeIds,
        CancellationToken cancellationToken = default
    )
    {
        return await _treatmentFoodRepository.GetByCarbIntakeIdsAsync(
            carbIntakeIds,
            cancellationToken
        );
    }

    /// <inheritdoc />
    public async Task<TreatmentFood?> BuildEntryAsync(
        Guid carbIntakeId,
        CarbIntakeFoodValues values,
        TreatmentFood? existing,
        CancellationToken cancellationToken = default
    )
    {
        var timeOffset = values.TimeOffsetMinutes ?? existing?.TimeOffsetMinutes ?? 0;
        var note = values.Note is null ? existing?.Note : values.Note.Trim() is { Length: > 0 } text ? text : null;

        if (existing != null
            && values.FoodId == null
            && !values.Carbs.HasValue
            && !values.Portions.HasValue
            && !values.InputMode.HasValue)
        {
            return new TreatmentFood
            {
                Id = existing.Id,
                CarbIntakeId = carbIntakeId,
                FoodId = existing.FoodId,
                Portions = existing.Portions,
                Carbs = existing.Carbs,
                CarbsUnknown = existing.CarbsUnknown,
                TimeOffsetMinutes = timeOffset,
                Note = note,
            };
        }

        Guid? foodId = existing?.FoodId;
        CatalogFoodPortion? catalogFood = null;

        if (!string.IsNullOrWhiteSpace(values.FoodId))
        {
            catalogFood = await _foodRepository.GetCatalogFoodAsync(values.FoodId, cancellationToken);

            if (catalogFood == null)
                return null;
            foodId = catalogFood.Id;
        }
        else if (foodId.HasValue)
        {
            catalogFood = await _foodRepository.GetCatalogFoodAsync(foodId.Value, cancellationToken);
        }

        // A line needs carbs above 0 to be worth adding, but unknown carbs can turn out to be 0.
        if (existing is { CarbsUnknown: true } && values.Carbs == 0m && foodId == existing.FoodId)
        {
            return new TreatmentFood
            {
                CarbIntakeId = carbIntakeId,
                FoodId = foodId,
                Portions = existing.Portions,
                Carbs = 0m,
                TimeOffsetMinutes = timeOffset,
                Note = note,
            };
        }

        var portions = values.Portions ?? existing?.Portions ?? 0m;
        var carbs = values.Carbs ?? existing?.Carbs ?? 0m;

        var inputMode = values.InputMode ?? (
            values.Carbs.HasValue && !values.Portions.HasValue
                ? CarbIntakeFoodInputMode.Carbs
                : CarbIntakeFoodInputMode.Portions);

        if (!foodId.HasValue)
        {
            return carbs <= 0m
                ? null
                : new TreatmentFood
                {
                    CarbIntakeId = carbIntakeId,
                    FoodId = null,
                    Portions = 0m,
                    Carbs = carbs,
                    TimeOffsetMinutes = timeOffset,
                    Note = note,
                };
        }

        if (catalogFood?.CarbsPerPortion.OrUnknown(ValueLimits.Grams)?.ToDecimal() is not { } carbsPerPortion)
            return null;

        if (inputMode == CarbIntakeFoodInputMode.Portions)
        {
            if (portions <= 0m) return null;
            carbs = Math.Round(carbsPerPortion * portions, 1, MidpointRounding.AwayFromZero);
        }
        else
        {
            if (carbs < 0m || carbsPerPortion <= 0m) return null;
            portions = Math.Round(carbs / carbsPerPortion, 2, MidpointRounding.AwayFromZero);
            if (portions <= 0m) return null;
        }

        return new TreatmentFood
        {
            CarbIntakeId = carbIntakeId,
            FoodId = foodId,
            Portions = portions,
            Carbs = carbs,
            TimeOffsetMinutes = timeOffset,
            Note = note,
        };
    }

    /// <inheritdoc />
    public async Task<TreatmentFood> AddAsync(
        TreatmentFood entry,
        CancellationToken cancellationToken = default
    )
    {
        _logger.LogDebug("Creating food entry for carb intake {CarbIntakeId}", entry.CarbIntakeId);
        return await _treatmentFoodRepository.CreateAsync(entry, cancellationToken);
    }

    /// <inheritdoc />
    public Task AddFirstAsync(
        IReadOnlyCollection<TreatmentFood> entries,
        CancellationToken cancellationToken = default
    ) => _treatmentFoodRepository.CreateFirstAsync(entries, cancellationToken);

    /// <inheritdoc />
    public Task ReplaceForCarbIntakesAsync(
        IReadOnlyCollection<Guid> carbIntakeIds,
        IReadOnlyCollection<TreatmentFood> entries,
        CancellationToken cancellationToken = default
    ) => _treatmentFoodRepository.ReplaceForCarbIntakesAsync(carbIntakeIds, entries, cancellationToken);

    /// <inheritdoc />
    public async Task<TreatmentFood?> UpdateAsync(
        TreatmentFood entry,
        CancellationToken cancellationToken = default
    )
    {
        _logger.LogDebug("Updating food entry {EntryId}", entry.Id);
        return await _treatmentFoodRepository.UpdateAsync(entry, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        _logger.LogDebug("Deleting food entry {EntryId}", id);
        return await _treatmentFoodRepository.DeleteAsync(id, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<int> CountByFoodIdAsync(Guid foodId, CancellationToken cancellationToken = default)
    {
        return await _treatmentFoodRepository.CountByFoodIdAsync(foodId, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<int> ClearFoodReferencesByFoodIdAsync(Guid foodId, CancellationToken cancellationToken = default)
    {
        _logger.LogDebug("Clearing food references for food {FoodId}", foodId);
        return await _treatmentFoodRepository.ClearFoodReferencesByFoodIdAsync(foodId, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<int> DeleteByFoodIdAsync(Guid foodId, CancellationToken cancellationToken = default)
    {
        _logger.LogDebug("Deleting all attribution entries for food {FoodId}", foodId);
        return await _treatmentFoodRepository.DeleteByFoodIdAsync(foodId, cancellationToken);
    }
}
