using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.Configuration;

/// <summary>
/// What an in-app alarm of an urgency does now, decided by <see cref="AlarmProfileSelection.Resolve"/>.
/// </summary>
public class EffectiveAlarm
{
    [JsonPropertyName("profile")]
    public AlarmProfileConfiguration Profile { get; set; } = new();

    /// <summary>
    /// False when the person switched alarms off: no overlay and no sound.
    /// </summary>
    [JsonPropertyName("fire")]
    public bool Fire { get; set; }

    [JsonPropertyName("playSound")]
    public bool PlaySound { get; set; }

    /// <summary>
    /// The people the alarm offers to call, empty when the profile shows none.
    /// </summary>
    [JsonPropertyName("emergencyContacts")]
    public List<EmergencyContactConfig> EmergencyContacts { get; set; } = new();
}
