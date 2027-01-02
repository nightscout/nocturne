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
            AdditionalPropertiesJson = WithUploadedFields(null, food, stored: null),
        };
    }

    /// <summary>
    /// Convert database entity to domain model
    /// </summary>
    public static Food ToDomainModel(FoodEntity entity)
    {
        RowsAsRead.Read(entity);
        var uploaded = MapperHelpers.DeserializeJson<JsonObject>(entity.AdditionalPropertiesJson);
        var date = LongOf(uploaded, DateKey);
        var food = new Food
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
        ForgetUnstatedZeros(food, uploaded?[StatedZerosKey] as JsonArray);
        return food;
    }

    /// <summary>
    /// Update entity with values from domain model
    /// </summary>
    /// <remarks>The row keeps the source it was stored under: no edit, from a client or a pull, changes its owner.</remarks>
    public static void UpdateEntity(FoodEntity entity, Food food)
    {
        entity.AdditionalPropertiesJson = WithUploadedFields(entity.AdditionalPropertiesJson, food, ToDomainModel(entity));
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
    }

    private const string DateKey = "date";
    private const string UtcOffsetKey = "utcOffset";

    /// <summary>
    /// Where <see cref="Food.ExtensionData"/> is kept: nested, so that no key another writer puts in the additional
    /// properties is served as an uploaded field.
    /// </summary>
    private const string ExtensionDataKey = "extensionData";

    /// <summary>
    /// Where the amounts a client stated as 0 are kept, by <see cref="AmountsOf"/> path. The columns hold 0 for an
    /// amount nobody stated too, as in every row stored before this key was.
    /// </summary>
    private const string StatedZerosKey = "statedZeros";

    /// <summary>
    /// The additional properties of <paramref name="json"/> with the time <paramref name="food"/> was dated, its
    /// <see cref="Food.ExtensionData"/> and the amounts it states as 0. What <paramref name="food"/> leaves null stays
    /// as stored.
    /// </summary>
    /// <param name="json">The additional properties as stored.</param>
    /// <param name="food">The food written.</param>
    /// <param name="stored">The food the row held before, or null for a new row.</param>
    private static string? WithUploadedFields(string? json, Food food, Food? stored)
    {
        // A time no date can hold could not be served as created_at
        var date = food.Date is { } mills && mills >= 0 && RepresentableInstant.Holds(mills) ? food.Date : null;
        var zeros = StatedZeros(food, stored);
        var properties = MapperHelpers.DeserializeJson<JsonObject>(json);
        if (date is null && food.ExtensionData is null && zeros.Count == 0 && properties?.ContainsKey(StatedZerosKey) != true)
            return json;

        properties ??= [];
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

        if (zeros.Count > 0)
            properties[StatedZerosKey] = JsonSerializer.SerializeToNode(zeros);
        else
            properties.Remove(StatedZerosKey);

        return properties.Count > 0 ? properties.ToJsonString() : null;
    }

    /// <summary>
    /// The paths of the amounts <paramref name="food"/> states as 0. A food that is no whole document states one only
    /// where <paramref name="stored"/> states that amount, as 0 or as the value the write takes away.
    /// </summary>
    private static List<string> StatedZeros(Food food, Food? stored)
    {
        var zeros = AmountsOf(food).Where(amount => amount.Value == 0).Select(amount => amount.Path);
        if (food.IsWholeDocument)
            return [.. zeros];
        if (stored is null)
            return [];

        var stated = AmountsOf(stored).Where(amount => amount.Value is not null).Select(amount => amount.Path).ToHashSet(StringComparer.Ordinal);
        return [.. zeros.Where(stated.Contains)];
    }

    /// <summary>Makes each 0 of <paramref name="food"/> that <paramref name="stated"/> does not list an amount that is not stated.</summary>
    private static void ForgetUnstatedZeros(Food food, JsonArray? stated)
    {
        var paths = (stated ?? []).Select(path => path?.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        foreach (var amount in AmountsOf(food).Where(amount => amount.Value == 0 && !paths.Contains(amount.Path)))
            amount.Forget();
    }

    /// <summary>
    /// Every amount of <paramref name="food"/> and of the foods in a quickpick, each under a path that names it. A
    /// quickpick's food is named by its name and which food of that name it is, so it is the same one after a move.
    /// </summary>
    private static IEnumerable<(string Path, double? Value, Action Forget)> AmountsOf(Food food) =>
        Food.Amounts
            .Select(amount => (amount.Name, amount.Get(food), (Action)(() => amount.Set(food, null))))
            .Concat((food.Foods ?? []).Where(item => item is not null)
                .GroupBy(item => (item.Name ?? "").Trim(), StringComparer.Ordinal)
                .SelectMany(same => same.SelectMany((item, index) => QuickPickFood.Amounts.Select(amount =>
                    ($"foods.{amount.Name}[{index}]:{same.Key}", amount.Get(item), (Action)(() => amount.Set(item, null)))))));

    private static long? LongOf(JsonObject? properties, string key) =>
        properties?[key] is JsonValue value && value.TryGetValue(out long number) ? number : null;
}
