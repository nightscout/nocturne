using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Nocturne.Core.Constants;

namespace Nocturne.Core.Models.Configuration;

/// <summary>
/// xDrip+-inspired alarm profile configuration.
/// Stored as JSONB in the database for flexibility and easy extensibility.
/// Each user can have multiple alarm profiles with complex, customizable behavior.
/// </summary>
/// <seealso cref="UserAlarmConfiguration"/>
/// <seealso cref="AlarmTriggerType"/>
/// <seealso cref="AlarmPriority"/>
public class AlarmProfileConfiguration
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>
    /// User-defined name for this alarm (e.g., "Urgent Low", "Nighttime High")
    /// </summary>
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// The type of alarm condition to check
    /// </summary>
    [JsonPropertyName("alarmType")]
    public AlarmTriggerType AlarmType { get; set; } = AlarmTriggerType.High;

    /// <summary>
    /// Glucose threshold that triggers this alarm (in mg/dL)
    /// </summary>
    [JsonPropertyName("threshold")]
    public int Threshold { get; set; }

    /// <summary>
    /// For range alarms, the upper bound (threshold is lower bound)
    /// </summary>
    [JsonPropertyName("thresholdHigh")]
    public double? ThresholdHigh { get; set; }

    /// <summary>
    /// Lead time in minutes for forecast alerts.
    /// </summary>
    [JsonPropertyName("forecastLeadTimeMinutes")]
    public int? ForecastLeadTimeMinutes { get; set; }

    /// <summary>
    /// Delayed raise - only trigger if above/below threshold for this many minutes
    /// Prevents alarms for brief spikes/dips. Set to 0 for immediate triggering.
    /// </summary>
    [JsonPropertyName("persistenceMinutes")]
    public int PersistenceMinutes { get; set; } = 0;

    [JsonPropertyName("audio")]
    public AlarmAudioSettings Audio { get; set; } = new();

    [JsonPropertyName("vibration")]
    public AlarmVibrationSettings Vibration { get; set; } = new();

    /// <summary>
    /// Visual settings (screen flash, colors)
    /// </summary>
    [JsonPropertyName("visual")]
    public AlarmVisualSettings Visual { get; set; } = new();

    [JsonPropertyName("snooze")]
    public AlarmSnoozeSettings Snooze { get; set; } = new();

    /// <summary>
    /// Time-of-day schedule - when this alarm is active
    /// </summary>
    [JsonPropertyName("schedule")]
    public AlarmScheduleSettings Schedule { get; set; } = new();

    /// <summary>
    /// Priority level for this alarm (affects notification behavior)
    /// </summary>
    [JsonPropertyName("priority")]
    public AlarmPriority Priority { get; set; } = AlarmPriority.Normal;

    /// <summary>
    /// Override quiet hours for this alarm
    /// </summary>
    [JsonPropertyName("overrideQuietHours")]
    public bool OverrideQuietHours { get; set; }

    /// <summary>
    /// Order for display in UI (lower numbers first)
    /// </summary>
    [JsonPropertyName("displayOrder")]
    public int DisplayOrder { get; set; }

    [JsonPropertyName("createdAt")]
    public DateTimeOffset? CreatedAt { get; set; }

    /// <summary>
    /// Timestamp when this profile was last modified
    /// </summary>
    [JsonPropertyName("updatedAt")]
    public DateTimeOffset? UpdatedAt { get; set; }

    /// <summary>
    /// The generic profile of a type: what an in-app alarm plays when the tenant has no profile for it.
    /// </summary>
    /// <remarks>
    /// The four glucose thresholds are the consensus edges of <see cref="TargetGroups.Default"/>, the
    /// ones the statistics judge by: the target range for Low and High, and the level-2 limits
    /// (<see cref="GlucoseConstants.VeryLowMgdl"/>, <see cref="GlucoseConstants.VeryHighMgdl"/>) for the urgent alarms.
    /// </remarks>
    public static AlarmProfileConfiguration DefaultFor(AlarmTriggerType type)
    {
        var urgent = type is AlarmTriggerType.UrgentHigh or AlarmTriggerType.UrgentLow;
        var consensus = ClinicalTargets.ForPopulation(TargetGroups.Default);
        var (name, description, threshold, soundId, flashColor, snooze, priority, forecastLead) = type switch
        {
            AlarmTriggerType.UrgentHigh => ("Urgent High", "Critical high glucose alert", (int)GlucoseConstants.VeryHighMgdl, "alarm-urgent", "var(--glucose-very-high)", 15, AlarmPriority.Critical, (int?)null),
            AlarmTriggerType.Low => ("Low", "Below target range", (int)consensus.TargetLow, "alarm-low", "var(--glucose-low)", 15, AlarmPriority.High, null),
            AlarmTriggerType.UrgentLow => ("Urgent Low", "Critical low glucose alert", (int)GlucoseConstants.VeryLowMgdl, "alarm-urgent", "var(--glucose-very-high)", 5, AlarmPriority.Critical, null),
            AlarmTriggerType.RisingFast => ("Rising Fast", "Glucose rising rapidly", 3, "alert", "var(--glucose-high)", 30, AlarmPriority.Normal, null),
            AlarmTriggerType.FallingFast => ("Falling Fast", "Glucose falling rapidly", 3, "alert", "var(--primary)", 15, AlarmPriority.High, null),
            AlarmTriggerType.StaleData => ("Stale Data", "No new readings received", 15, "alert", "var(--muted-foreground)", 30, AlarmPriority.Normal, null),
            AlarmTriggerType.ForecastLow => ("Forecast Low", "Predicted to go low soon", 80, "alarm-low", "var(--glucose-low)", 15, AlarmPriority.High, 30),
            AlarmTriggerType.Custom => ("Custom Alarm", "Custom glucose range alert", 100, "alarm-default", "var(--primary)", 30, AlarmPriority.Normal, null),
            _ => ("High", "Above target range", (int)consensus.TargetHigh, "alarm-high", "var(--glucose-high)", 30, AlarmPriority.Normal, null),
        };
        return new AlarmProfileConfiguration
        {
            Id = $"default-{type.ToString().ToLowerInvariant()}",
            Name = name,
            Description = description,
            AlarmType = type,
            Threshold = threshold,
            ForecastLeadTimeMinutes = forecastLead,
            Priority = priority,
            OverrideQuietHours = urgent,
            Audio = new AlarmAudioSettings { SoundId = soundId },
            Visual = new AlarmVisualSettings
            {
                ScreenFlash = urgent,
                FlashColor = flashColor,
                ShowEmergencyContacts = urgent,
            },
            Snooze = new AlarmSnoozeSettings { DefaultMinutes = snooze },
        };
    }
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AlarmTriggerType
{
    /// <summary>Above threshold</summary>
    High,

    /// <summary>Below threshold</summary>
    Low,

    /// <summary>Above urgent high threshold</summary>
    UrgentHigh,

    /// <summary>Below urgent low threshold</summary>
    UrgentLow,

    /// <summary>Rising too fast (delta-based)</summary>
    RisingFast,

    /// <summary>Falling too fast (delta-based)</summary>
    FallingFast,

    /// <summary>No data received for a period</summary>
    StaleData,

    /// <summary>Forecasted low glucose</summary>
    ForecastLow,

    /// <summary>Custom - uses thresholdHigh for range</summary>
    Custom,
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AlarmPriority
{
    /// <summary>Low priority - can be silenced easily</summary>
    Low,

    Normal,

    /// <summary>High priority - louder, more persistent</summary>
    High,

    /// <summary>Critical - overrides all quiet settings, maximum volume</summary>
    Critical,
}

public class AlarmAudioSettings
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Sound identifier - can be built-in or custom audio file reference
    /// </summary>
    [JsonPropertyName("soundId")]
    public string SoundId { get; set; } = "alarm-default";

    /// <summary>
    /// Path to custom audio file (if using custom sound)
    /// </summary>
    [JsonPropertyName("customSoundUrl")]
    public string? CustomSoundUrl { get; set; }

    /// <summary>
    /// Whether to use ascending volume (starts quiet, gets louder)
    /// </summary>
    [JsonPropertyName("ascendingVolume")]
    public bool AscendingVolume { get; set; }

    /// <summary>
    /// Starting volume percentage (0-100) when ascending volume is enabled
    /// </summary>
    [JsonPropertyName("startVolume")]
    public int StartVolume { get; set; } = 20;

    /// <summary>
    /// Maximum volume percentage (0-100)
    /// </summary>
    [JsonPropertyName("maxVolume")]
    public int MaxVolume { get; set; } = 100;

    /// <summary>
    /// Seconds to reach max volume when ascending
    /// </summary>
    [JsonPropertyName("ascendDurationSeconds")]
    public int AscendDurationSeconds { get; set; } = 30;

    /// <summary>
    /// How many times to repeat the sound (0 = until acknowledged)
    /// </summary>
    [JsonPropertyName("repeatCount")]
    public int RepeatCount { get; set; } = 0;
}

public class AlarmVibrationSettings
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// The named pattern: <see cref="AlarmVibrationPatterns.Sound"/>, "short", "long", "sos" or "continuous".
    /// <see cref="AlarmVibrationPatterns.For"/> reads it.
    /// </summary>
    [JsonPropertyName("pattern")]
    public string Pattern { get; set; } = AlarmVibrationPatterns.Sound;

    /// <summary>
    /// Custom vibration pattern as array of milliseconds [vibrate, pause, vibrate, pause, ...], which wins
    /// over <see cref="Pattern"/>.
    /// </summary>
    [JsonPropertyName("customPattern")]
    public List<int>? CustomPattern { get; set; }
}

/// <summary>
/// Visual settings for an alarm (screen flash, colors)
/// </summary>
public class AlarmVisualSettings
{
    [JsonPropertyName("screenFlash")]
    public bool ScreenFlash { get; set; }

    /// <summary>
    /// Color to use for screen flash (hex format or CSS variable)
    /// </summary>
    [JsonPropertyName("flashColor")]
    public string FlashColor { get; set; } = "";

    /// <summary>
    /// Flash frequency in milliseconds
    /// </summary>
    [JsonPropertyName("flashIntervalMs")]
    public int FlashIntervalMs { get; set; } = 1000;

    /// <summary>
    /// Whether to show a persistent banner until acknowledged
    /// </summary>
    [JsonPropertyName("persistentBanner")]
    public bool PersistentBanner { get; set; } = true;

    /// <summary>
    /// Whether to turn on the screen when alarm triggers
    /// </summary>
    [JsonPropertyName("wakeScreen")]
    public bool WakeScreen { get; set; } = true;

    /// <summary>
    /// Whether to show emergency contacts during the alarm overlay
    /// </summary>
    [JsonPropertyName("showEmergencyContacts")]
    public bool ShowEmergencyContacts { get; set; }

    /// <summary>
    /// Custom instructions to display to emergency contacts
    /// </summary>
    [JsonPropertyName("emergencyInstructions")]
    public string? EmergencyInstructions { get; set; }
}

public class AlarmSnoozeSettings
{
    /// <summary>
    /// Default snooze duration in minutes
    /// </summary>
    [JsonPropertyName("defaultMinutes")]
    public int DefaultMinutes { get; set; } = 15;

    /// <summary>
    /// Available snooze duration options in minutes
    /// </summary>
    [JsonPropertyName("options")]
    public List<int> Options { get; set; } = new() { 5, 10, 15, 30, 60 };

    /// <summary>
    /// Maximum snooze duration allowed in minutes
    /// </summary>
    [JsonPropertyName("maxMinutes")]
    public int MaxMinutes { get; set; } = 120;

    /// <summary>
    /// Maximum number of times alarm can be snoozed
    /// </summary>
    [JsonPropertyName("maxSnoozeCount")]
    public int? MaxSnoozeCount { get; set; }
}

/// <summary>
/// Time-of-day schedule for when alarm is active
/// </summary>
public class AlarmScheduleSettings
{
    /// <summary>
    /// Whether scheduling is enabled (if false, alarm is always active)
    /// </summary>
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }

    [JsonPropertyName("activeRanges")]
    public List<TimeRange> ActiveRanges { get; set; } = new();

    /// <summary>
    /// Days of week when alarm is active (0=Sunday, 6=Saturday)
    /// If empty, active every day
    /// </summary>
    [JsonPropertyName("activeDays")]
    public List<int>? ActiveDays { get; set; }

    [JsonPropertyName("timezone")]
    public string? Timezone { get; set; }
}

public class TimeRange
{
    /// <summary>
    /// Start time in HH:mm format (24-hour)
    /// </summary>
    [JsonPropertyName("startTime")]
    public string StartTime { get; set; } = "00:00";

    /// <summary>
    /// End time in HH:mm format (24-hour)
    /// </summary>
    [JsonPropertyName("endTime")]
    public string EndTime { get; set; } = "23:59";
}

/// <summary>
/// Complete user alarm configuration containing all profiles and global settings.
/// This is the root object stored in JSONB.
/// </summary>
/// <seealso cref="AlarmProfileConfiguration"/>
public class UserAlarmConfiguration
{
    /// <summary>
    /// Version for migration purposes
    /// </summary>
    [JsonPropertyName("version")]
    public int Version { get; set; } = 1;

    /// <summary>
    /// Global master switch for all alarms
    /// </summary>
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    [JsonPropertyName("soundEnabled")]
    public bool SoundEnabled { get; set; } = true;

    [JsonPropertyName("vibrationEnabled")]
    public bool VibrationEnabled { get; set; } = true;

    /// <summary>
    /// Global volume level (0-100)
    /// </summary>
    [JsonPropertyName("globalVolume")]
    [Range(0, 100)]
    public int GlobalVolume { get; set; } = 80;

    [JsonPropertyName("profiles")]
    public List<AlarmProfileConfiguration> Profiles { get; set; } = new();

    [JsonPropertyName("customSounds")]
    public List<CustomSoundReference> CustomSounds { get; set; } = new();

    /// <summary>
    /// Emergency contacts to notify for urgent alarms
    /// </summary>
    [JsonPropertyName("emergencyContacts")]
    public List<EmergencyContactConfig> EmergencyContacts { get; set; } = new();
}

public class CustomSoundReference
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    /// <summary>User-defined display name for the sound.</summary>
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    /// <summary>URL to the uploaded audio file.</summary>
    [JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;

    /// <summary>Duration of the sound in seconds, if known.</summary>
    [JsonPropertyName("durationSeconds")]
    public int? DurationSeconds { get; set; }

    [JsonPropertyName("uploadedAt")]
    public DateTimeOffset? UploadedAt { get; set; }
}

/// <summary>
/// Enhanced emergency contact with more notification options
/// </summary>
public class EmergencyContactConfig
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = Guid.NewGuid().ToString();

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    /// <summary>Phone number for SMS or call notifications.</summary>
    [JsonPropertyName("phone")]
    public string? Phone { get; set; }

    /// <summary>Email address for email notifications.</summary>
    [JsonPropertyName("email")]
    public string? Email { get; set; }

    /// <summary>
    /// Only notify for critical priority alarms
    /// </summary>
    [JsonPropertyName("criticalOnly")]
    public bool CriticalOnly { get; set; } = true;

    /// <summary>
    /// Delay before notifying (allows user to acknowledge first)
    /// </summary>
    [JsonPropertyName("delayMinutes")]
    public int DelayMinutes { get; set; } = 5;

    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;
}
