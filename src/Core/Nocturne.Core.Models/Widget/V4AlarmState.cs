using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.Widget;

/// <summary>
/// An open alert of a warning or critical rule, for a display.
/// </summary>
public class V4AlarmState
{
    /// <summary>
    /// 2 for a critical rule, 1 for a warning rule, as on the alarm hub.
    /// </summary>
    [JsonPropertyName("level")]
    public int Level { get; set; }

    /// <summary>
    /// <c>urgent_low</c>, <c>low</c>, <c>urgent_high</c> or <c>high</c> for a rule about one direction,
    /// urgent when it is critical. For any other rule, its condition type, such as <c>signal_loss</c>.
    /// </summary>
    [JsonPropertyName("type")]
    public string Type { get; set; } = string.Empty;

    /// <summary>
    /// The name of the rule.
    /// </summary>
    [JsonPropertyName("message")]
    public string Message { get; set; } = string.Empty;

    /// <summary>
    /// When the alert opened, in milliseconds since the Unix epoch.
    /// </summary>
    [JsonPropertyName("triggeredMills")]
    public long TriggeredMills { get; set; }

    /// <summary>Whether someone acknowledged the alert for everyone.</summary>
    [JsonPropertyName("isAcknowledged")]
    public bool IsAcknowledged { get; set; }

    /// <summary>
    /// Whether the alarm does not sound now: it is acknowledged, snoozed, held back by Do Not Disturb or
    /// by another rule, muted by the caller, or its rule was turned off while it was open.
    /// </summary>
    [JsonPropertyName("isSilenced")]
    public bool IsSilenced { get; set; }

    /// <summary>
    /// When the snooze that silences the alarm ends, in milliseconds since the Unix epoch. Null when it is
    /// not silenced, or is silenced with no set end, as an acknowledged alarm is.
    /// </summary>
    [JsonPropertyName("silenceExpiresMills")]
    public long? SilenceExpiresMills { get; set; }
}
