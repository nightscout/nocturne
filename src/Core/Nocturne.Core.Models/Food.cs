using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nocturne.Core.Models.Attributes;
using Nocturne.Core.Models.Queries;
using Nocturne.Core.Models.Serializers;

namespace Nocturne.Core.Models;

/// <summary>
/// Nightscout food record for the API.
/// Compatible with the legacy Nightscout food collection.
/// Records with <c>type="quickpick"</c> are composite shortcuts containing multiple <see cref="QuickPickFood"/> items.
/// </summary>
/// <seealso cref="QuickPickFood"/>
/// <seealso cref="ConnectorFoodEntry"/>
[JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
public class Food
{
    private double? _portion, _carbs, _fat, _protein, _energy;

    /// <summary>The amounts a document can leave out.</summary>
    public static IReadOnlyList<FoodAmount<Food>> Amounts { get; } =
    [
        new("portion", food => food._portion, (food, amount) => food._portion = amount),
        new("carbs", food => food._carbs, (food, amount) => food._carbs = amount),
        new("fat", food => food._fat, (food, amount) => food._fat = amount),
        new("protein", food => food._protein, (food, amount) => food._protein = amount),
        new("energy", food => food._energy, (food, amount) => food._energy = amount),
    ];

    /// <summary>The field names a find on the food collection may name: the wire names of its properties.</summary>
    private static readonly IReadOnlySet<string> WireFields = typeof(Food)
        .GetProperties()
        .Select(p => p.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name)
        .OfType<string>()
        .ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// Why a find cannot select foods exactly, or null when it can: it names a field the collection does
    /// not have, or uses an operator <see cref="FindQuery.Matches"/> cannot apply. Either could widen a
    /// delete past what the find names.
    /// </summary>
    public static string? FindRefusal(FindQuery query)
    {
        var unsupported = query.Fields.Where(f => !WireFields.Contains(f)).Order().ToList();
        if (unsupported.Count > 0)
            return $"The food collection cannot be filtered on: {string.Join(", ", unsupported)}.";

        return query.HasInexactCondition ? "The find uses an operator the food collection cannot apply." : null;
    }

    /// <summary>
    /// MongoDB ObjectId
    /// </summary>
    [JsonPropertyName("_id")]
    public string? Id { get; set; }

    /// <summary>
    /// Whether the create that answered this food stored it for the first time, rather than onto a food of its id
    /// stored before, a deleted one included.
    /// </summary>
    [JsonIgnore]
    public bool IsNewHere { get; set; }

    /// <summary>
    /// Type of record ("food" or "quickpick")
    /// </summary>
    [JsonPropertyName("type")]
    public string Type { get; set; } = "food";

    [JsonPropertyName("category")]
    public string Category { get; set; } = string.Empty;

    [JsonPropertyName("subcategory")]
    public string Subcategory { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("portion")]
    public double Portion
    {
        get => _portion ?? 0;
        set => _portion = FoodAmounts.Stated(value);
    }

    /// <summary>
    /// Carbohydrates in grams per portion
    /// </summary>
    [JsonPropertyName("carbs")]
    public double Carbs
    {
        get => _carbs ?? 0;
        set => _carbs = FoodAmounts.Stated(value);
    }

    /// <summary>
    /// Fat content in grams per portion
    /// </summary>
    [JsonPropertyName("fat")]
    public double Fat
    {
        get => _fat ?? 0;
        set => _fat = FoodAmounts.Stated(value);
    }

    /// <summary>
    /// Protein content in grams per portion
    /// </summary>
    [JsonPropertyName("protein")]
    public double Protein
    {
        get => _protein ?? 0;
        set => _protein = FoodAmounts.Stated(value);
    }

    /// <summary>
    /// Energy content in kilojoules per portion
    /// </summary>
    [JsonPropertyName("energy")]
    public double Energy
    {
        get => _energy ?? 0;
        set => _energy = FoodAmounts.Stated(value);
    }

    /// <summary>
    /// Glycemic index (1-3: 1=low, 2=medium, 3=high)
    /// </summary>
    [JsonPropertyName("gi")]
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public int Gi { get; set; } = 2;

    /// <summary>
    /// Unit of measurement (g, ml, pcs, oz)
    /// </summary>
    [JsonPropertyName("unit")]
    public string Unit { get; set; } = "g";

    // QuickPick specific properties

    /// <summary>
    /// Foods included in a quickpick (only for type="quickpick")
    /// </summary>
    [JsonPropertyName("foods")]
    public List<QuickPickFood>? Foods { get; set; }

    /// <summary>
    /// Restores <c>Unit</c> to "g" when blank, and <c>Gi</c> to 2 when outside 1-3.
    /// </summary>
    public void ApplyUnitAndGiDefaults()
    {
        if (string.IsNullOrWhiteSpace(Unit))
        {
            Unit = "g";
        }

        if (Gi < 1 || Gi > 3)
        {
            Gi = 2;
        }
    }

    /// <summary>
    /// Whether to hide after use (only for type="quickpick")
    /// </summary>
    [JsonPropertyName("hideafteruse")]
    [JsonConverter(typeof(FlexibleNonNullableBooleanJsonConverter))]
    public bool HideAfterUse { get; set; }

    /// <summary>
    /// Whether the quickpick is hidden (only for type="quickpick")
    /// </summary>
    [JsonPropertyName("hidden")]
    [JsonConverter(typeof(FlexibleNonNullableBooleanJsonConverter))]
    public bool Hidden { get; set; }

    /// <summary>
    /// Display position for quickpicks (only for type="quickpick")
    /// </summary>
    [JsonPropertyName("position")]
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public int Position { get; set; } = 99999;

    /// <summary>
    /// Creation timestamp (ISO 8601 format)
    /// This is set by the server when a record is created
    /// </summary>
    [JsonPropertyName("created_at")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CreatedAt { get; set; }

    /// <summary>The time its uploader dated the food (Unix milliseconds), which v3 uploads need; null when none was sent.</summary>
    [JsonPropertyName("date")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonConverter(typeof(FlexibleNullableLongConverter))]
    public long? Date { get; set; }

    /// <summary>The offset in minutes of the <see cref="Date"/> its uploader sent; null with no date.</summary>
    [JsonPropertyName("utcOffset")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonConverter(typeof(FlexibleNullableLongConverter))]
    public long? UtcOffset { get; set; }

    /// <summary>
    /// The server write stamp (Unix milliseconds) a v3 history read pages on, moved by every edit and
    /// by the delete.
    /// </summary>
    [JsonPropertyName("srvModified")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? SrvModified { get; set; }

    /// <summary>The server creation stamp (Unix milliseconds).</summary>
    [JsonPropertyName("srvCreated")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? SrvCreated { get; set; }

    /// <summary>
    /// <c>false</c> on a deleted document, which a v3 history read still returns so a syncing client
    /// learns of the delete; unset on a live one, as Nightscout leaves it.
    /// </summary>
    [JsonPropertyName("isValid")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? IsValid { get; set; }

    /// <summary>
    /// The connector that published this food, one of <see cref="Core.Constants.DataSources"/>; null
    /// on a food created in Nocturne.
    /// </summary>
    [JsonPropertyName("data_source")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [NocturneOnly]
    public string? DataSource { get; set; }

    /// <summary>
    /// The other top-level fields of the food as sent, such as the <c>app</c> of a v3 upload. Null when the writer
    /// knows none, and a write then keeps those stored; empty when the document has none.
    /// </summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }

    /// <summary>
    /// Whether the food was read from a whole Nightscout document (<see cref="AsWholeDocument"/>). A 0 in any other
    /// food can be a default its writer filled in.
    /// </summary>
    [JsonIgnore]
    public bool IsWholeDocument { get; private set; }

    /// <summary>
    /// Marks the food as a whole document: storing it states each amount it was given, 0 included, and removes every
    /// field and amount it does not have.
    /// </summary>
    public void AsWholeDocument()
    {
        IsWholeDocument = true;
        ExtensionData ??= [];
    }

    /// <summary>
    /// Whether a field <see cref="ExtensionData"/> holds under <paramref name="name"/> is stored: not a credential,
    /// which every reader of the food would see, not <c>identifier</c>, which each reader takes from the record, and
    /// not a name of the food's own in another case, which a write that ignores case would read as that field.
    /// </summary>
    public static bool KeepsField(string name) => !ReservedFields.Contains(name);

    private static readonly IReadOnlySet<string> ReservedFields =
        WireFields.Append("identifier").Concat(UploadedCredentials.Names).ToHashSet(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Food item within a quickpick
/// </summary>
[JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
public class QuickPickFood
{
    private double? _portion, _carbs;

    /// <summary>The amounts a document can leave out.</summary>
    public static IReadOnlyList<FoodAmount<QuickPickFood>> Amounts { get; } =
    [
        new("portion", food => food._portion, (food, amount) => food._portion = amount),
        new("carbs", food => food._carbs, (food, amount) => food._carbs = amount),
    ];

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("portion")]
    public double Portion
    {
        get => _portion ?? 0;
        set => _portion = FoodAmounts.Stated(value);
    }

    /// <summary>
    /// Carbohydrates in grams per portion
    /// </summary>
    [JsonPropertyName("carbs")]
    public double Carbs
    {
        get => _carbs ?? 0;
        set => _carbs = FoodAmounts.Stated(value);
    }

    [JsonPropertyName("unit")]
    public string Unit { get; set; } = "g";

    /// <summary>
    /// Number of portions for this food in the quickpick
    /// </summary>
    [JsonPropertyName("portions")]
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public double Portions { get; set; } = 1.0;

    /// <summary>
    /// The other fields of the food as sent: an editor copies the whole food into the quickpick, and writes back
    /// what it reads.
    /// </summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? AdditionalProperties { get; set; }
}
