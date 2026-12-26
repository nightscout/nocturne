using System.Text.Json;
using System.Text.Json.Nodes;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.Mappers;

/// <summary>
/// Mapper for converting between Food domain models and FoodEntity database entities
/// </summary>
public static class FoodMapper
{
    /// <summary>
    /// Convert domain model to database entity
    /// </summary>
    public static FoodEntity ToEntity(Food food)
    {
        return new FoodEntity
        {
            Id = RecordIdKey.ParseIdToGuid(food.Id),
            OriginalId = MongoObjectId.IsObjectIdAnyCase(food.Id) ? food.Id : null,
            Type = food.Type,
            Category = food.Category,
            Subcategory = food.Subcategory,
            Name = food.Name,
            Portion = food.Portion,
            Carbs = food.Carbs,
            Fat = food.Fat,
            Protein = food.Protein,
            Energy = food.Energy,
            Gi = (GlycemicIndex)food.Gi,
            Unit = food.Unit,
            Foods = food.Foods != null ? JsonSerializer.Serialize(food.Foods) : null,
            HideAfterUse = food.HideAfterUse,
            Hidden = food.Hidden,
            Position = food.Position,
            ExternalSource = food.DataSource,
            AdditionalPropertiesJson = WithUploadedFields(null, food),
        };
    }

    /// <summary>
    /// Convert database entity to domain model
    /// </summary>
    public static Food ToDomainModel(FoodEntity entity)
    {
        var uploaded = MapperHelpers.DeserializeJson<JsonObject>(entity.AdditionalPropertiesJson);
        var date = LongOf(uploaded, DateKey);
        return new Food
        {
            Id = entity.OriginalId ?? entity.Id.ToString(),
            Type = entity.Type,
            Category = entity.Category,
            Subcategory = entity.Subcategory,
            Name = entity.Name,
            Portion = entity.Portion,
            Carbs = entity.Carbs,
            Fat = entity.Fat,
            Protein = entity.Protein,
            Energy = entity.Energy,
            Gi = (int)entity.Gi,
            Unit = entity.Unit,
            Foods = MapperHelpers.DeserializeJson<List<QuickPickFood>>(entity.Foods),
            HideAfterUse = entity.HideAfterUse,
            Hidden = entity.Hidden,
            Position = entity.Position,
            DataSource = entity.ExternalSource,
            Date = date,
            UtcOffset = LongOf(uploaded, UtcOffsetKey),
            ExtensionData = uploaded?[ExtensionDataKey] is JsonObject extension
                ? extension.Deserialize<Dictionary<string, JsonElement>>()
                : null,
            // Nightscout's v3 create sets created_at from the date; a food with none has the time it was stored
            CreatedAt = date is { } mills ? IsoTimestamp.FromUnixMilliseconds(mills) : IsoTimestamp.Format(entity.SysCreatedAt),
            SrvModified = entity.SysUpdatedAt.ToMills(),
            SrvCreated = entity.SysCreatedAt.ToMills(),
        };
    }

    /// <summary>
    /// Update entity with values from domain model
    /// </summary>
    /// <remarks>The row keeps the source it was stored under: no edit, from a client or a pull, changes its owner.</remarks>
    public static void UpdateEntity(FoodEntity entity, Food food)
    {
        entity.Type = food.Type;
        entity.Category = food.Category;
        entity.Subcategory = food.Subcategory;
        entity.Name = food.Name;
        entity.Portion = food.Portion;
        entity.Carbs = food.Carbs;
        entity.Fat = food.Fat;
        entity.Protein = food.Protein;
        entity.Energy = food.Energy;
        entity.Gi = (GlycemicIndex)food.Gi;
        entity.Unit = food.Unit;
        entity.Foods = food.Foods != null ? JsonSerializer.Serialize(food.Foods) : null;
        entity.HideAfterUse = food.HideAfterUse;
        entity.Hidden = food.Hidden;
        entity.Position = food.Position;
        entity.AdditionalPropertiesJson = WithUploadedFields(entity.AdditionalPropertiesJson, food);
    }

    private const string DateKey = "date";
    private const string UtcOffsetKey = "utcOffset";

    /// <summary>
    /// Where <see cref="Food.ExtensionData"/> is kept: nested, so that no key another writer puts in the additional
    /// properties is served as an uploaded field.
    /// </summary>
    private const string ExtensionDataKey = "extensionData";

    /// <summary>
    /// The additional properties with the time <paramref name="food"/> was dated and its
    /// <see cref="Food.ExtensionData"/>. A food that states one of them not, as an edit in Nocturne does not, leaves
    /// the one stored.
    /// </summary>
    private static string? WithUploadedFields(string? stored, Food food)
    {
        // A time no date can hold could not be served as created_at
        var date = food.Date is { } mills && mills >= 0 && mills <= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds() ? food.Date : null;
        if (date is null && food.ExtensionData is null)
            return stored;

        var properties = MapperHelpers.DeserializeJson<JsonObject>(stored) ?? [];
        if (date is not null)
        {
            properties[DateKey] = date;
            properties[UtcOffsetKey] = food.UtcOffset ?? 0;
        }

        if (food.ExtensionData is { } sent)
        {
            var kept = sent.Where(field => Food.KeepsField(field.Key)).ToDictionary();
            if (kept.Count > 0)
                properties[ExtensionDataKey] = JsonSerializer.SerializeToNode(kept);
            else
                properties.Remove(ExtensionDataKey);
        }

        return properties.Count > 0 ? properties.ToJsonString() : null;
    }

    private static long? LongOf(JsonObject? properties, string key) =>
        properties?[key] is JsonValue value && value.TryGetValue(out long number) ? number : null;
}
