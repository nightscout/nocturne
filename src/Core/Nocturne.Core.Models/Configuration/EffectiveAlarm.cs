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

    /// <summary>
    /// Whether the device plays the sound: the alarm's sound switch and the profile's audio switch are
    /// on, and Do not disturb does not mute the profile.
    /// </summary>
    [JsonPropertyName("playSound")]
    public bool PlaySound { get; set; }

    /// <summary>The sound the device plays: the profile's, else the default of the alarm's urgency.</summary>
    [JsonPropertyName("soundId")]
    public string SoundId { get; set; } = string.Empty;

    /// <summary>
    /// Whether the tenant stores any profile of this urgency, however its schedule or its switch is set.
    /// False means <see cref="Profile"/> is the generic profile of the urgency.
    /// </summary>
    [JsonPropertyName("hasStoredProfile")]
    public bool HasStoredProfile { get; set; }

    /// <summary>
    /// Whether the device vibrates: the alarm's vibration switch and the profile's own are both on, and
    /// Do not disturb does not mute the profile. It does not depend on the sound switches.
    /// </summary>
    [JsonPropertyName("vibrate")]
    public bool Vibrate { get; set; }

    /// <summary>
    /// What the device vibrates when it <see cref="Vibrate"/>s, as <see cref="AlarmVibrationPatterns.For"/>
    /// resolves it from the profile and <see cref="SoundId"/>.
    /// </summary>
    [JsonPropertyName("vibrationPattern")]
    public List<int> VibrationPattern { get; set; } = new();

    /// <summary>
    /// The profile's maximum volume (0-100) scaled by the alarm's global volume.
    /// </summary>
    [JsonPropertyName("maxVolume")]
    public int MaxVolume { get; set; }

    /// <summary>
    /// The profile's start volume (0-100) scaled by the alarm's global volume.
    /// </summary>
    [JsonPropertyName("startVolume")]
    public int StartVolume { get; set; }

    /// <summary>
    /// The people the alarm offers to call, empty when the profile shows none.
    /// </summary>
    [JsonPropertyName("emergencyContacts")]
    public List<EmergencyContactConfig> EmergencyContacts { get; set; } = new();
}
