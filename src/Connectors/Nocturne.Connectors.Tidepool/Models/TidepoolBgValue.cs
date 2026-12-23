using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nocturne.Connectors.Tidepool.Models;

public class TidepoolBgValue
{
    [JsonPropertyName("deviceId")]
    public string? DeviceId { get; set; }

    [JsonPropertyName("deviceTime")]
    public DateTime? DeviceTime { get; set; }

    [JsonPropertyName("guid")]
    public string? Guid { get; set; }

    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("time")]
    public DateTime? Time { get; set; }

    [JsonPropertyName("units")]
    public string Units { get; set; } = string.Empty;

    [JsonPropertyName("value")]
    public double Value { get; set; }

    [JsonPropertyName("uploadId")]
    public string? UploadId { get; set; }

    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("annotations")]
    public TidepoolAnnotation?[]? Annotations { get; set; }
}

/// <summary>A note Tidepool's uploader leaves on a datum about a value the device did not state plainly.</summary>
public class TidepoolAnnotation
{
    /// <summary>
    /// Glucose was past what the device can measure: <see cref="Value"/> is <c>low</c> or <c>high</c>, and the datum's
    /// own value is one unit past the device's threshold.
    /// </summary>
    public const string OutOfRange = "bg/out-of-range";

    [JsonPropertyName("code")]
    public string? Code { get; set; }

    /// <summary>What it holds depends on the code, so it is not always a string.</summary>
    [JsonPropertyName("value")]
    public JsonElement? Value { get; set; }
}
