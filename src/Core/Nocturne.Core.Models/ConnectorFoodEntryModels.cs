using System.Text.Json.Serialization;

namespace Nocturne.Core.Models;

/// <summary>
/// Status for connector food entries awaiting matching or resolution.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ConnectorFoodEntryStatus
{
    /// <summary>Entry has been imported but not yet matched to a Nocturne treatment</summary>
    Pending,

    /// <summary>Entry has been matched to an existing <see cref="Treatment"/></summary>
    Matched,

    /// <summary>Entry was processed and no matching treatment was found; kept as a standalone record</summary>
    Standalone,

    Deleted,
}

/// <summary>
/// What accepting a match did to a <see cref="ConnectorFoodEntry"/> and the carb intake it was offered for.
/// </summary>
/// <remarks>The default is <see cref="NotFound"/>, so an outcome nobody set never reads as a link.</remarks>
public enum AcceptMatchOutcome
{
    /// <summary>The food entry or the carb intake does not exist; nothing was written.</summary>
    NotFound,

    /// <summary>
    /// The food entry is already matched to another carb intake, or was dismissed or withdrawn;
    /// nothing was written.
    /// </summary>
    AlreadyResolved,

    /// <summary>An earlier accept already linked the food entry to this carb intake; nothing was written.</summary>
    AlreadyLinked,

    /// <summary>The food entry was linked to the carb intake by this call.</summary>
    Linked,
}

/// <summary>
/// What dismissing a <see cref="ConnectorFoodEntry"/> did.
/// </summary>
/// <remarks>The default is <see cref="NotFound"/>, so an outcome nobody set never reads as a dismissal.</remarks>
public enum DismissMatchOutcome
{
    /// <summary>The food entry does not exist; nothing was changed.</summary>
    NotFound,

    /// <summary>The food entry is matched or withdrawn; nothing was changed.</summary>
    AlreadyResolved,

    /// <summary>An earlier dismiss already marked the food entry standalone; nothing was changed.</summary>
    AlreadyDismissed,

    /// <summary>The food entry was dismissed by this call.</summary>
    Dismissed,
}

/// <summary>
/// Connector-imported food entry for matching and attribution.
/// </summary>
/// <seealso cref="ConnectorFoodEntryStatus"/>
/// <seealso cref="Food"/>
public class ConnectorFoodEntry
{
    /// <summary>Unique identifier (UUID v7)</summary>
    [JsonPropertyName("id")]
    public Guid Id { get; set; }

    /// <summary>Identifier of the connector that imported this entry (e.g., "MyFitnessPal", "Glooko")</summary>
    [JsonPropertyName("connectorSource")]
    public string ConnectorSource { get; set; } = string.Empty;

    /// <summary>ID of the food log entry in the external system</summary>
    [JsonPropertyName("externalEntryId")]
    public string ExternalEntryId { get; set; } = string.Empty;

    /// <summary>ID of the specific food item in the external system's food database</summary>
    [JsonPropertyName("externalFoodId")]
    public string ExternalFoodId { get; set; } = string.Empty;

    /// <summary>
    /// ID of the matched Nocturne <see cref="Food"/> record, populated after deduplication resolves the food item.
    /// </summary>
    [JsonPropertyName("foodId")]
    public Guid? FoodId { get; set; }

    /// <summary>Resolved Nocturne <see cref="Food"/> record (populated in API responses, null in storage)</summary>
    [JsonPropertyName("food")]
    public Food? Food { get; set; }

    /// <summary>
    /// The name of the logged food: that of <see cref="Food"/>, or the name the source sent when the food list
    /// does not hold the food. Null when neither is known.
    /// </summary>
    [JsonPropertyName("foodName")]
    public string? FoodName { get; set; }

    /// <summary>When the food was consumed (as reported by the external system)</summary>
    [JsonPropertyName("consumedAt")]
    public DateTimeOffset ConsumedAt { get; set; }

    /// <summary>When the entry was logged in the external app (may differ from <see cref="ConsumedAt"/>)</summary>
    [JsonPropertyName("loggedAt")]
    public DateTimeOffset? LoggedAt { get; set; }

    /// <summary>Meal name or context as provided by the connector (e.g., "Breakfast", "Lunch")</summary>
    [JsonPropertyName("mealName")]
    public string MealName { get; set; } = string.Empty;

    /// <summary>Carbohydrate amount in grams for the consumed serving, or null when the source did not report it</summary>
    [JsonPropertyName("carbs")]
    public decimal? Carbs { get; set; }

    /// <summary>Protein amount in grams for the consumed serving, or null when the source did not report it</summary>
    [JsonPropertyName("protein")]
    public decimal? Protein { get; set; }

    /// <summary>Fat amount in grams for the consumed serving, or null when the source did not report it</summary>
    [JsonPropertyName("fat")]
    public decimal? Fat { get; set; }

    /// <summary>Energy in kilojoules for the consumed serving, or null when the source did not report it</summary>
    [JsonPropertyName("energy")]
    public decimal? Energy { get; set; }

    /// <summary>Dietary fibre in grams for the consumed serving, or null when the source did not report it</summary>
    [JsonPropertyName("fiber")]
    public decimal? Fiber { get; set; }

    /// <summary>
    /// Every nutrient the source reported for the consumed serving, as it named and measured them, or null
    /// when it reported none beyond the fields above.
    /// </summary>
    [JsonPropertyName("nutrients")]
    public List<FoodNutrient>? Nutrients { get; set; }

    /// <summary>
    /// How many portions of the catalog food were eaten. <see cref="ServingDescription"/> is in the serving the
    /// person logged, which can be another size.
    /// </summary>
    [JsonPropertyName("servings")]
    public decimal Servings { get; set; }

    /// <summary>Human-readable description of the whole amount logged (e.g., "1 cup", "2 x 100 g")</summary>
    [JsonPropertyName("servingDescription")]
    public string? ServingDescription { get; set; }

    /// <summary>Current matching/resolution status of this entry</summary>
    [JsonPropertyName("status")]
    public ConnectorFoodEntryStatus Status { get; set; } = ConnectorFoodEntryStatus.Pending;

    /// <summary>The carb intake the entry is a food line of, while <see cref="Status"/> is Matched, or was before a delete of the connector's data; null otherwise or when not recorded</summary>
    [JsonPropertyName("matchedCarbIntakeId")]
    public Guid? MatchedCarbIntakeId { get; set; }

    /// <summary>When the entry was matched or marked as standalone/deleted</summary>
    [JsonPropertyName("resolvedAt")]
    public DateTimeOffset? ResolvedAt { get; set; }
}

/// <summary>
/// Import payload for connector food entries.
/// Used by connectors to push food log data into Nocturne for matching.
/// </summary>
/// <seealso cref="ConnectorFoodEntry"/>
/// <seealso cref="ConnectorFoodImport"/>
public class ConnectorFoodEntryImport
{
    /// <summary>Identifier of the connector submitting this entry (e.g., "MyFitnessPal")</summary>
    [JsonPropertyName("connectorSource")]
    public string ConnectorSource { get; set; } = string.Empty;

    /// <summary>ID of the food log entry in the external system (used for deduplication)</summary>
    [JsonPropertyName("externalEntryId")]
    public string ExternalEntryId { get; set; } = string.Empty;

    /// <summary>
    /// The ids the entry can be stored under from the time its carbs were unknown, when <see cref="ExternalEntryId"/>
    /// holds the carbs, those of the entry or the total of its meal. The first entry stored under one of them takes <see cref="ExternalEntryId"/>.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyList<string> UnmeasuredEntryIds { get; set; } = [];

    /// <summary>ID of the food item in the external system's food database</summary>
    [JsonPropertyName("externalFoodId")]
    public string ExternalFoodId { get; set; } = string.Empty;

    [JsonPropertyName("consumedAt")]
    public DateTimeOffset ConsumedAt { get; set; }

    /// <summary>When the entry was logged in the external app</summary>
    [JsonPropertyName("loggedAt")]
    public DateTimeOffset? LoggedAt { get; set; }

    /// <summary>
    /// Meal name or context (e.g., "Breakfast"), or null when the source did not name the meal this
    /// time, which keeps the name already stored for the entry.
    /// </summary>
    [JsonPropertyName("mealName")]
    public string? MealName { get; set; }

    /// <summary>Carbohydrate amount in grams for the consumed serving, or null when the source did not report it</summary>
    [JsonPropertyName("carbs")]
    public decimal? Carbs { get; set; }

    /// <summary>Protein amount in grams for the consumed serving, or null when the source did not report it</summary>
    [JsonPropertyName("protein")]
    public decimal? Protein { get; set; }

    /// <summary>Fat amount in grams for the consumed serving, or null when the source did not report it</summary>
    [JsonPropertyName("fat")]
    public decimal? Fat { get; set; }

    /// <summary>Energy in kilojoules for the consumed serving, or null when the source did not report it</summary>
    [JsonPropertyName("energy")]
    public decimal? Energy { get; set; }

    /// <summary>Dietary fibre in grams for the consumed serving, or null when the source did not report it</summary>
    [JsonPropertyName("fiber")]
    public decimal? Fiber { get; set; }

    /// <summary>Every nutrient the source reported for the consumed serving (<see cref="ConnectorFoodEntry.Nutrients"/>)</summary>
    [JsonPropertyName("nutrients")]
    public List<FoodNutrient>? Nutrients { get; set; }

    /// <summary>How many portions of the catalog food were eaten (<see cref="ConnectorFoodEntry.Servings"/>)</summary>
    [JsonPropertyName("servings")]
    public decimal Servings { get; set; }

    /// <summary>Human-readable description of the whole amount logged (<see cref="ConnectorFoodEntry.ServingDescription"/>)</summary>
    [JsonPropertyName("servingDescription")]
    public string? ServingDescription { get; set; }

    /// <summary>
    /// True when <see cref="ConsumedAt"/> was inferred rather than reported by the external system.
    /// MyFitnessPal returns no usable timestamp, so the hour is derived from the meal name, which is
    /// itself recovered per sync and can fail. An inferred time carrying no <see cref="MealName"/>
    /// will not overwrite the time and meal name already stored for an entry, so a sync that could
    /// not determine the meal cannot undo what an earlier one established.
    /// </summary>
    [JsonPropertyName("isTimeInferred")]
    public bool IsTimeInferred { get; set; }

    /// <summary>
    /// The meal name stored for the entry, when <see cref="ConsumedAt"/> was inferred from it because the
    /// source gave neither a time nor a meal name this time. The time then overwrites the stored one while the
    /// entry still holds this name. The source did not send it, so it is never written as a <see cref="MealName"/>.
    /// </summary>
    [JsonIgnore]
    public string? StoredMealName { get; set; }

    /// <summary>
    /// Whether the import corrects the time of an entry already stored, after a change to the time zone history. It
    /// tells of no new meal, so it raises no match suggestion.
    /// </summary>
    [JsonIgnore]
    public bool IsRecorrection { get; set; }

    /// <summary>
    /// Whether the run that imports the entry stores its carbs too, and links the two afterwards. The entry then raises
    /// no match suggestion: before its own carbs are there, the nearest meal is another one.
    /// </summary>
    [JsonIgnore]
    public bool BringsItsCarbs { get; set; }

    /// <summary>
    /// An id that entries of several meals shared, which this one can be stored under. A row found there takes
    /// <see cref="ExternalEntryId"/> in place, when it is of the meal of this entry and that id is free.
    /// </summary>
    [JsonIgnore]
    public string? FormerExternalEntryId { get; set; }

    /// <summary>
    /// The legacy id of the carb intake the source stores the carbs of the entry in, which tells the meal of a row under
    /// <see cref="FormerExternalEntryId"/>. Nothing reads it without one.
    /// </summary>
    [JsonIgnore]
    public string? CarbIntakeLegacyId { get; set; }

    /// <summary>
    /// Whether the entry is older than a scheduled run reads, and is read again after a delete. Stored as new, it
    /// waits for a match and raises no suggestion of its own: the suggestions of years would push out today's.
    /// </summary>
    [JsonIgnore]
    public bool IsHistory { get; set; }

    /// <summary>
    /// Optional food details for upsert/deduplication of the food item in the Nocturne food database.
    /// When provided, Nocturne will create or update a <see cref="Food"/> record using the external food data.
    /// </summary>
    [JsonPropertyName("food")]
    public ConnectorFoodImport? Food { get; set; }
}

/// <summary>
/// Food details used for connector food deduplication.
/// Provides enough data to create or match a <see cref="Food"/> record in the Nocturne food database.
/// </summary>
/// <seealso cref="ConnectorFoodEntryImport"/>
/// <seealso cref="Food"/>
public class ConnectorFoodImport
{
    /// <summary>ID of the food item in the external system's database (used for deduplication)</summary>
    [JsonPropertyName("externalId")]
    public string ExternalId { get; set; } = string.Empty;

    /// <summary>Human-readable name of the food item</summary>
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    /// <summary>Brand name of the food item (if applicable)</summary>
    [JsonPropertyName("brandName")]
    public string? BrandName { get; set; }

    /// <summary>
    /// Carbohydrate amount in grams per standard portion, or null when the source did not report it. The food
    /// list holds only foods with known carbs, so such a food only names its entry.
    /// </summary>
    [JsonPropertyName("carbs")]
    public decimal? Carbs { get; set; }

    /// <summary>Protein amount in grams per standard portion</summary>
    [JsonPropertyName("protein")]
    public decimal? Protein { get; set; }

    /// <summary>Fat amount in grams per standard portion</summary>
    [JsonPropertyName("fat")]
    public decimal? Fat { get; set; }

    /// <summary>Energy in kilojoules per standard portion</summary>
    [JsonPropertyName("energy")]
    public decimal? Energy { get; set; }

    /// <summary>Standard portion size (numeric quantity)</summary>
    [JsonPropertyName("portion")]
    public decimal Portion { get; set; }

    /// <summary>Unit of measurement for the portion (e.g., "g", "ml", "oz")</summary>
    [JsonPropertyName("unit")]
    public string? Unit { get; set; }

    /// <summary>
    /// Whether the source describes the food in the serving last logged, and not always in the same one. A stored
    /// food then keeps the size it was first stored with, since the food lines of earlier meals count portions of
    /// that size; an entry of another size counts portions of the stored one, and only an import of the stored size
    /// corrects its values.
    /// </summary>
    [JsonIgnore]
    public bool IsLoggedSize { get; set; }
}

/// <summary>One nutrient amount a connector reported for a food entry.</summary>
public class FoodNutrient
{
    /// <summary>The source's name for the nutrient, as sent (Google Health: <c>DIETARY_FIBER</c>, <c>SODIUM</c>, ...).</summary>
    [JsonPropertyName("nutrient")]
    public string Nutrient { get; set; } = string.Empty;

    [JsonPropertyName("amount")]
    public decimal Amount { get; set; }

    /// <summary>The unit of <see cref="Amount"/>: <c>g</c> for a mass, <c>kcal</c> for an energy.</summary>
    [JsonPropertyName("unit")]
    public string Unit { get; set; } = string.Empty;
}
