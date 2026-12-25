using System.Globalization;
using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.Configuration;

/// <summary>
/// How loud an in-app alarm is, as the v2 notification that raised it names it: a warning or an
/// urgent alarm.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AlarmUrgency
{
    Warning,
    Urgent,
}

/// <summary>
/// Picks the alarm profile an in-app alarm plays.
/// </summary>
/// <seealso cref="AlarmProfileConfiguration"/>
public static class AlarmProfileSelection
{
    /// <summary>
    /// The alarm of an urgency the configuration gives at <paramref name="now"/>: the
    /// <see cref="Effective"/> profile, whether it fires, the sound it plays (the profile's, else the
    /// urgency's default), whether it plays that sound and vibrates, the pattern it vibrates and the
    /// volumes it plays at.
    /// </summary>
    /// <param name="config">The tenant's alarm configuration.</param>
    /// <param name="urgency">Whether the alarm is a warning or an urgent alarm.</param>
    /// <param name="now">The moment a schedule is read at.</param>
    /// <param name="tenantZone">
    /// The zone a schedule without its own reads the clock in. Without one, UTC.
    /// </param>
    /// <param name="quietHours">
    /// Whether the tenant's Do not disturb is in effect now, which mutes both the sound and the
    /// vibration of a profile that does not <see cref="AlarmProfileConfiguration.OverrideQuietHours"/>.
    /// Vibration does not depend on the sound switches.
    /// </param>
    public static EffectiveAlarm Resolve(
        UserAlarmConfiguration config,
        AlarmUrgency urgency,
        DateTimeOffset now,
        TimeZoneInfo? tenantZone,
        bool quietHours
    )
    {
        var profile = Effective(config.Profiles, urgency, now, tenantZone);
        var soundId = profile.Audio?.SoundId is { } own && !string.IsNullOrWhiteSpace(own) ? own : AlarmDefaultSounds.For(urgency);

        return new EffectiveAlarm
        {
            Profile = profile,
            HasStoredProfile = (config.Profiles ?? []).Any(p => UrgencyOf(p.AlarmType) == urgency),
            Fire = config.Enabled,
            PlaySound = PlaysSound(config, profile, quietHours),
            Vibrate =
                config.VibrationEnabled
                && profile.Vibration is not { Enabled: false }
                && !MutedByDoNotDisturb(profile, quietHours),
            SoundId = soundId,
            VibrationPattern = AlarmVibrationPatterns.For(profile, soundId),
            MaxVolume = ScaledVolume((profile.Audio ?? new()).MaxVolume, config.GlobalVolume),
            StartVolume = ScaledVolume((profile.Audio ?? new()).StartVolume, config.GlobalVolume),
            EmergencyContacts = profile.Visual is { ShowEmergencyContacts: true }
                ? (config.EmergencyContacts ?? []).Where(c => c is { Enabled: true }).ToList()
                : [],
        };
    }

    private static int ScaledVolume(int volume, int globalVolume) =>
        (int)ScaledRounding.Round(
            Math.Clamp(volume, 0, 100) * Math.Clamp(globalVolume, 0, 100) / 100.0,
            0,
            MidpointRounding.AwayFromZero
        );

    private static bool PlaysSound(UserAlarmConfiguration config, AlarmProfileConfiguration profile, bool quietHours) =>
        config.SoundEnabled
        && profile.Audio is not { Enabled: false }
        && !MutedByDoNotDisturb(profile, quietHours);

    private static bool MutedByDoNotDisturb(AlarmProfileConfiguration profile, bool quietHours) =>
        quietHours && !profile.OverrideQuietHours;

    /// <summary>
    /// The first enabled profile, by <see cref="AlarmProfileConfiguration.DisplayOrder"/>, whose type has
    /// the urgency and whose schedule is active at <paramref name="now"/>. With none, the generic profile
    /// of the urgency: <see cref="AlarmTriggerType.UrgentLow"/> for urgent and
    /// <see cref="AlarmTriggerType.Low"/> for a warning.
    /// </summary>
    /// <param name="profiles">The tenant's alarm profiles.</param>
    /// <param name="urgency">Whether the alarm is a warning or an urgent alarm.</param>
    /// <param name="now">The moment a schedule is read at.</param>
    /// <param name="tenantZone">
    /// The zone a schedule without its own reads the clock in. Without one, UTC.
    /// </param>
    public static AlarmProfileConfiguration Effective(
        IEnumerable<AlarmProfileConfiguration>? profiles,
        AlarmUrgency urgency,
        DateTimeOffset now,
        TimeZoneInfo? tenantZone
    )
    {
        var match = (profiles ?? [])
            .Where(p => p.Enabled && UrgencyOf(p.AlarmType) == urgency)
            .OrderBy(p => p.DisplayOrder)
            .FirstOrDefault(p => IsActive(p.Schedule, now, tenantZone));

        return match
            ?? AlarmProfileConfiguration.DefaultFor(
                urgency == AlarmUrgency.Urgent ? AlarmTriggerType.UrgentLow : AlarmTriggerType.Low
            );
    }

    private static AlarmUrgency? UrgencyOf(AlarmTriggerType type) =>
        type switch
        {
            AlarmTriggerType.UrgentLow or AlarmTriggerType.UrgentHigh => AlarmUrgency.Urgent,
            AlarmTriggerType.Low or AlarmTriggerType.High => AlarmUrgency.Warning,
            _ => null,
        };

    private static bool IsActive(AlarmScheduleSettings? schedule, DateTimeOffset now, TimeZoneInfo? tenantZone)
    {
        if (schedule is not { Enabled: true })
        {
            return true;
        }

        var zone =
            TimeZoneHelper.TryGetTimeZoneInfoFromId(schedule.Timezone, out var own) ? own
            : tenantZone ?? TimeZoneInfo.Utc;
        var local = TimeZoneInfo.ConvertTime(now, zone);
        var minute = local.Hour * 60 + local.Minute;

        return schedule.ActiveRanges.Any(range => range is not null && InRange(range, minute, local.DayOfWeek, schedule.ActiveDays));
    }

    /// <remarks>
    /// A range that ends before it starts crosses midnight. The days then name the day it started on, so
    /// the part after midnight belongs to the day before.
    /// </remarks>
    private static bool InRange(TimeRange range, int minute, DayOfWeek day, List<int>? activeDays)
    {
        if (!TryMinutes(range.StartTime, out var start) || !TryMinutes(range.EndTime, out var end))
        {
            return false;
        }

        var crosses = end < start;
        var inside = crosses ? minute >= start || minute <= end : minute >= start && minute <= end;
        if (!inside)
        {
            return false;
        }

        if (activeDays is not { Count: > 0 })
        {
            return true;
        }

        var startedOn = crosses && minute <= end ? (int)(day + 6) % 7 : (int)day;
        return activeDays.Contains(startedOn);
    }

    private static bool TryMinutes(string? time, out int minutes)
    {
        minutes = 0;
        if (!TimeOnly.TryParseExact(time, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            return false;
        }

        minutes = parsed.Hour * 60 + parsed.Minute;
        return true;
    }
}
