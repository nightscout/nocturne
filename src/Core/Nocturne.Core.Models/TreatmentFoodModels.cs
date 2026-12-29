using System.Text.Json.Serialization;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Models;

/// <summary>
/// Food attribution entry linked to a carb intake record.
/// </summary>
/// <seealso cref="Food"/>
/// <seealso cref="TreatmentFoodBreakdown"/>
[JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
public class TreatmentFood
{
    [JsonPropertyName("id")]
    public Guid Id { get; set; }

    /// <summary>The V4 carb intake record this food is attributed to.</summary>
    [JsonPropertyName("carbIntakeId")]
    public Guid CarbIntakeId { get; set; }

    /// <summary>The <see cref="Food"/> record this attribution references, or null for unspecified carbs.</summary>
    [JsonPropertyName("foodId")]
    public Guid? FoodId { get; set; }

    [JsonPropertyName("portions")]
    public decimal Portions { get; set; }

    /// <summary>Total carbohydrates from this food attribution (grams).</summary>
    [JsonPropertyName("carbs")]
    public decimal Carbs { get; set; }

    /// <summary>
    /// Whether the carbs of the food are not known. <see cref="Carbs"/> is then 0, so the food takes no part of
    /// the carb intake it is linked to.
    /// </summary>
    [JsonPropertyName("carbsUnknown")]
    public bool CarbsUnknown { get; set; }

    /// <summary>Time offset in minutes from the carb intake timestamp (for staggered eating).</summary>
    [JsonPropertyName("timeOffsetMinutes")]
    public int TimeOffsetMinutes { get; set; }

    /// <summary>Optional note about this food attribution.</summary>
    [JsonPropertyName("note")]
    public string? Note { get; set; }

    [JsonIgnore]
    public DateTime CreatedAt { get; set; }

    /// <summary>Whether the line is as it was inserted.</summary>
    [JsonIgnore]
    public bool IsUnedited { get; set; }

    /// <summary>Denormalized food name from the <see cref="Food"/> record.</summary>
    [JsonPropertyName("foodName")]
    public string? FoodName { get; set; }

    /// <summary>Denormalized carbohydrates per portion from the <see cref="Food"/> record.</summary>
    [JsonPropertyName("carbsPerPortion")]
    public decimal? CarbsPerPortion { get; set; }

    /// <summary>Denormalized fat per portion from the <see cref="Food"/> record.</summary>
    [JsonPropertyName("fatPerPortion")]
    public decimal? FatPerPortion { get; set; }

    /// <summary>Denormalized protein per portion from the <see cref="Food"/> record.</summary>
    [JsonPropertyName("proteinPerPortion")]
    public decimal? ProteinPerPortion { get; set; }

    /// <summary>
    /// The label a carb intake shows for its food lines: each line's <see cref="FoodName"/>, else its
    /// <see cref="Note"/>, joined with ", ". Null when no line has a name.
    /// </summary>
    public static string? DeriveFoodType(IReadOnlyCollection<TreatmentFood> foods)
    {
        if (foods.Count == 0) return null;

        var names = foods
            .Select(f => f.FoodName ?? f.Note)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .ToList();

        return names.Count > 0 ? string.Join(", ", names) : null;
    }

    /// <summary>Sets <see cref="CarbIntake.FoodType"/> on each intake from the lines in <paramref name="foodsByCarbIntake"/>.</summary>
    public static void ApplyFoodTypes(IEnumerable<CarbIntake> carbIntakes, ILookup<Guid, TreatmentFood> foodsByCarbIntake)
    {
        foreach (var carbIntake in carbIntakes)
            carbIntake.FoodType = DeriveFoodType(foodsByCarbIntake[carbIntake.Id].ToList());
    }
}

/// <summary>One food record of a carb intake, with the name and category of the food it names.</summary>
/// <param name="FoodId">Null for a record of unspecified carbs.</param>
public sealed record CarbIntakeFood(Guid CarbIntakeId, Guid? FoodId, string? FoodName, string? FoodCategory);

/// <summary>
/// User-specific favorite <see cref="Food"/> entry for quick selection.
/// </summary>
/// <seealso cref="Food"/>
public class UserFoodFavorite
{
    [JsonPropertyName("id")]
    public Guid Id { get; set; }

    /// <summary>User who favorited this food.</summary>
    [JsonPropertyName("userId")]
    public string UserId { get; set; } = string.Empty;

    /// <summary>The favorited <see cref="Food"/> record ID.</summary>
    [JsonPropertyName("foodId")]
    public Guid FoodId { get; set; }
}

/// <summary>
/// Response model for how many meal attributions reference a specific <see cref="Food"/>.
/// </summary>
public class FoodAttributionCount
{
    /// <summary>The <see cref="Food"/> record ID.</summary>
    [JsonPropertyName("foodId")]
    public string FoodId { get; set; } = string.Empty;

    /// <summary>Number of <see cref="TreatmentFood"/> attributions referencing this food.</summary>
    [JsonPropertyName("count")]
    public int Count { get; set; }
}

/// <summary>
/// Aggregated food breakdown for a carb intake record, showing attributed vs unspecified carbs.
/// </summary>
/// <seealso cref="TreatmentFood"/>
[JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
public class TreatmentFoodBreakdown
{
    [JsonPropertyName("carbIntakeId")]
    public Guid CarbIntakeId { get; set; }

    /// <summary>Individual <see cref="TreatmentFood"/> attributions for this carb intake.</summary>
    [JsonPropertyName("foods")]
    public List<TreatmentFood> Foods { get; set; } = [];

    /// <summary>Whether any foods have been attributed to this carb intake.</summary>
    [JsonPropertyName("isAttributed")]
    public bool IsAttributed { get; set; }

    /// <summary>Total carbs accounted for by food attributions (grams).</summary>
    [JsonPropertyName("attributedCarbs")]
    public decimal AttributedCarbs { get; set; }

    /// <summary>Carbs not yet attributed to specific foods (grams), or null when the intake's own carbs are unknown.</summary>
    [JsonPropertyName("unspecifiedCarbs")]
    public decimal? UnspecifiedCarbs { get; set; }

    /// <summary>How many more grams the foods have than the carb intake, as after an edit of its carbs; 0 when they fit.</summary>
    [JsonPropertyName("excessCarbs")]
    public decimal ExcessCarbs { get; set; }
}

/// <summary>The catalog food a food attribution line points at: its id and the carbs in one portion.</summary>
public sealed record CatalogFoodPortion(Guid Id, double CarbsPerPortion);

/// <summary>
/// What a person gives for a food entry of a carb intake. <paramref name="FoodId"/> is the id or the legacy id of a
/// catalog food. No <paramref name="InputMode"/> means <see cref="CarbIntakeFoodInputMode.Carbs"/> when carbs are given
/// and portions are not, else <see cref="CarbIntakeFoodInputMode.Portions"/>. No <paramref name="Note"/> keeps the note
/// of the entry, and an empty one removes it.
/// </summary>
public sealed record CarbIntakeFoodValues(
    string? FoodId = null,
    decimal? Portions = null,
    decimal? Carbs = null,
    int? TimeOffsetMinutes = null,
    string? Note = null,
    CarbIntakeFoodInputMode? InputMode = null);

public enum CarbIntakeFoodInputMode
{
    Portions,
    Carbs,
}
