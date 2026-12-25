using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nocturne.Connectors.Tidepool.Models;

/// <summary>
/// A record that gives carbs: a <c>food</c>, in <see cref="Nutrition"/>, or a <c>wizard</c>, in <see cref="CarbInput"/>.
/// </summary>
public class TidepoolFood
{
    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("nutrition")]
    public TidepoolNutrition? Nutrition { get; set; }

    [JsonPropertyName("carbInput")]
    public double? CarbInput { get; set; }

    /// <summary>The unit of <see cref="CarbInput"/>, grams when there is none.</summary>
    [JsonPropertyName("carbUnits")]
    public string? CarbUnits { get; set; }

    /// <summary>The id of the bolus a wizard gave. Kept as JSON, since an embedded bolus must not cost the page it came in.</summary>
    [JsonPropertyName("bolus")]
    public JsonElement? Bolus { get; set; }

    [JsonPropertyName("time")]
    public DateTime? Time { get; set; }

    [JsonPropertyName("uploadId")]
    public string? UploadId { get; set; }
}

public class TidepoolNutrition
{
    [JsonPropertyName("carbohydrate")]
    public TidepoolCarbohydrate? Carbohydrate { get; set; }
}

public class TidepoolCarbohydrate
{
    [JsonPropertyName("net")]
    public double? Net { get; set; }

    [JsonPropertyName("units")]
    public string? Units { get; set; }
}
