using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.Mappers;

/// <summary>
/// Mapper for converting between TreatmentFood domain models and TreatmentFoodEntity database entities.
/// </summary>
public static class TreatmentFoodMapper
{
    /// <summary>
    /// Convert database entity to domain model.
    /// </summary>
    public static TreatmentFood ToDomainModel(TreatmentFoodEntity entity, FoodEntity? food = null)
    {
        return new TreatmentFood
        {
            Id = entity.Id,
            CarbIntakeId = entity.CarbIntakeId,
            FoodId = entity.FoodId,
            Portions = entity.Portions,
            Carbs = entity.Carbs,
            CarbsUnknown = entity.CarbsUnknown,
            TimeOffsetMinutes = entity.TimeOffsetMinutes,
            Note = entity.Note,
            CreatedAt = entity.SysCreatedAt,
            IsUnedited = entity.SysUpdatedAt == entity.SysCreatedAt,
            FoodName = food?.Name,
            CarbsPerPortion = food?.Carbs.OrUnknown(ValueLimits.Grams)?.ToDecimal(),
            FatPerPortion = food?.Fat.OrUnknown(ValueLimits.Grams)?.ToDecimal(),
            ProteinPerPortion = food?.Protein.OrUnknown(ValueLimits.Grams)?.ToDecimal(),
        };
    }

    /// <summary>
    /// Convert domain model to database entity.
    /// </summary>
    public static TreatmentFoodEntity ToEntity(TreatmentFood entry)
    {
        return new TreatmentFoodEntity
        {
            Id = entry.Id == Guid.Empty ? Guid.CreateVersion7() : entry.Id,
            CarbIntakeId = entry.CarbIntakeId,
            FoodId = entry.FoodId,
            Portions = entry.Portions,
            Carbs = entry.Carbs,
            CarbsUnknown = entry.CarbsUnknown,
            TimeOffsetMinutes = entry.TimeOffsetMinutes,
            Note = entry.Note,
        };
    }

    /// <summary>
    /// Update existing entity with values from domain model.
    /// </summary>
    public static void UpdateEntity(TreatmentFoodEntity entity, TreatmentFood entry)
    {
        entity.FoodId = entry.FoodId;
        entity.Portions = entry.Portions;
        entity.Carbs = entry.Carbs;
        entity.CarbsUnknown = entry.CarbsUnknown;
        entity.TimeOffsetMinutes = entry.TimeOffsetMinutes;
        entity.Note = entry.Note;
    }
}
