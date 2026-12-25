using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.Widget;

/// <summary>The basal rate at the instant of the summary.</summary>
public class V4BasalStatus
{
    /// <summary>The rate now, in units per hour. 0 while the pump is suspended.</summary>
    [JsonPropertyName("rate")]
    public double Rate { get; set; }

    /// <summary><see cref="BasalDeliveryOrigin.Inferred"/> when no pump record covers now and the rate is the schedule's, which is therapy data.</summary>
    [JsonPropertyName("origin")]
    public BasalDeliveryOrigin Origin { get; set; }

    /// <summary>
    /// Whether the rate delivers an extended bolus. Its <see cref="Origin"/> is then
    /// <see cref="BasalDeliveryOrigin.Manual"/>: widgets that are already installed drop a whole summary that names an
    /// origin they do not know.
    /// </summary>
    [JsonPropertyName("isExtendedBolus")]
    public bool IsExtendedBolus { get; set; }

    /// <summary>
    /// The rate the schedule gives now, under the profile and the override in force. Null when there is no
    /// schedule, or the caller may not read therapy settings.
    /// </summary>
    [JsonPropertyName("scheduledRate")]
    public double? ScheduledRate { get; set; }

    /// <summary>The name to show for the profile in force. Null when there is no schedule, or the caller may not read therapy settings.</summary>
    [JsonPropertyName("profileName")]
    public string? ProfileName { get; set; }

    /// <summary>When the pump began this rate, in milliseconds since Unix epoch. Null for the schedule's rate.</summary>
    [JsonPropertyName("startMills")]
    public long? StartMills { get; set; }

    /// <summary>When this rate ends, in milliseconds since Unix epoch. Null for the schedule's rate and for one with no end yet.</summary>
    [JsonPropertyName("endMills")]
    public long? EndMills { get; set; }

    /// <summary>
    /// The last instant the rate, the scheduled rate and the profile hold when nothing newer arrives, in
    /// milliseconds since Unix epoch by the server's clock: no later than the rate's end or the next change of the
    /// schedule, the profile or the override. After it they are unknown.
    /// </summary>
    [JsonPropertyName("holdsUntilMills")]
    public long HoldsUntilMills { get; set; }
}
