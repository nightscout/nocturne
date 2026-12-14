using System.Text.Json.Serialization;
using Nocturne.Core.Models.Attributes;

namespace Nocturne.Core.Models;

/// <summary>
/// A drink the person logged: how much fluid they took in, and when.
/// </summary>
/// <seealso cref="ProcessableDocumentBase"/>
public class FluidIntake : ProcessableDocumentBase
{
    [JsonPropertyName("_id")]
    public override string? Id { get; set; }

    [JsonPropertyName("created_at")]
    public override string? CreatedAt { get; set; }

    /// <summary>Timestamp in milliseconds since Unix epoch; setting it sets <see cref="Timestamp"/>.</summary>
    [JsonPropertyName("mills")]
    public override long Mills
    {
        get => Timestamp.ToMills();
        set => Timestamp = value.ToUtcDateTime();
    }

    /// <summary>When the drink was taken, as a UTC DateTime (source of truth).</summary>
    [JsonPropertyName("timestamp")]
    public DateTime Timestamp { get; set; }

    [JsonPropertyName("utcOffset")]
    public override int? UtcOffset { get; set; }

    /// <summary>The volume taken in, in millilitres.</summary>
    [JsonPropertyName("volumeMl")]
    public decimal VolumeMl { get; set; }

    [JsonPropertyName("device")]
    [Sanitizable]
    public string? Device { get; set; }

    [JsonPropertyName("enteredBy")]
    [Sanitizable]
    public string? EnteredBy { get; set; }

    /// <summary>The connector or app the record came from, one of <c>DataSources</c>.</summary>
    [JsonPropertyName("data_source")]
    [NocturneOnly]
    public string? DataSource { get; set; }

    /// <summary>
    /// Stable per-source identifier. With <see cref="DataSource"/> it makes a re-upload of the same
    /// drink update the stored record rather than add a second.
    /// </summary>
    [JsonPropertyName("syncIdentifier")]
    [NocturneOnly]
    public string? SyncIdentifier { get; set; }
}
