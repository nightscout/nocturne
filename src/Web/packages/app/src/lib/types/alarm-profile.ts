import { randomUUID } from "#lib/utils/index.js";
import {
  AlarmPriority,
  AlarmTriggerType,
  type AlarmProfileConfiguration,
} from "#lib/api/index.js";

/** Create a new alarm profile with default settings */
export function createDefaultAlarmProfile(
  type: AlarmTriggerType = AlarmTriggerType.High,
  name?: string
): AlarmProfileConfiguration {
  const now = new Date().toISOString();
  const defaults = getDefaultsForType(type);

  return {
    id: randomUUID(),
    name: name ?? defaults.name,
    description: defaults.description,
    enabled: true,
    alarmType: type,
    threshold: defaults.threshold,
    thresholdHigh: undefined,
    forecastLeadTimeMinutes: defaults.forecastLeadTimeMinutes,
    persistenceMinutes: 0,
    audio: {
      enabled: true,
      soundId: defaults.soundId,
      customSoundUrl: undefined,
      ascendingVolume: false,
      startVolume: 20,
      maxVolume: 100,
      ascendDurationSeconds: 30,
      repeatCount: 0,
    },
    vibration: {
      enabled: true,
      pattern: "short",
      customPattern: undefined,
    },
    visual: {
      screenFlash: type === AlarmTriggerType.UrgentHigh || type === AlarmTriggerType.UrgentLow,
      flashColor: defaults.flashColor,
      flashIntervalMs: 1000,
      persistentBanner: true,
      wakeScreen: true,
      showEmergencyContacts: type === AlarmTriggerType.UrgentHigh || type === AlarmTriggerType.UrgentLow,
    },
    snooze: {
      defaultMinutes: defaults.snoozeDefault,
      options: [5, 10, 15, 30, 60],
      maxMinutes: 120,
      maxSnoozeCount: undefined,
    },
    schedule: {
      enabled: false,
      activeRanges: [{ startTime: "00:00", endTime: "23:59" }],
      activeDays: undefined,
      timezone: undefined,
    },
    priority: defaults.priority,
    overrideQuietHours: type === AlarmTriggerType.UrgentHigh || type === AlarmTriggerType.UrgentLow,
    displayOrder: 0,
    createdAt: now,
    updatedAt: now,
  };
}

/** Get default settings for each alarm type */
function getDefaultsForType(type: AlarmTriggerType): {
  name: string;
  description: string;
  threshold: number;
  soundId: string;
  flashColor: string;
  snoozeDefault: number;
  priority: AlarmPriority;
  forecastLeadTimeMinutes?: number;
} {
  switch (type) {
    case AlarmTriggerType.UrgentHigh:
      return {
        name: "Urgent High",
        description: "Critical high glucose alert",
        threshold: 250,
        soundId: "alarm-urgent",
        flashColor: "var(--glucose-very-high)",
        snoozeDefault: 15,
        priority: AlarmPriority.Critical,
      };
    case AlarmTriggerType.High:
      return {
        name: "High",
        description: "Above target range",
        threshold: 180,
        soundId: "alarm-high",
        flashColor: "var(--glucose-high)",
        snoozeDefault: 30,
        priority: AlarmPriority.Normal,
      };
    case AlarmTriggerType.Low:
      return {
        name: "Low",
        description: "Below target range",
        threshold: 70,
        soundId: "alarm-low",
        flashColor: "var(--glucose-low)",
        snoozeDefault: 15,
        priority: AlarmPriority.High,
      };
    case AlarmTriggerType.UrgentLow:
      return {
        name: "Urgent Low",
        description: "Critical low glucose alert",
        threshold: 55,
        soundId: "alarm-urgent",
        flashColor: "var(--glucose-very-high)",
        snoozeDefault: 5,
        priority: AlarmPriority.Critical,
      };
    case AlarmTriggerType.RisingFast:
      return {
        name: "Rising Fast",
        description: "Glucose rising rapidly",
        threshold: 3, // mg/dL per minute
        soundId: "alert",
        flashColor: "var(--glucose-high)",
        snoozeDefault: 30,
        priority: AlarmPriority.Normal,
      };
    case AlarmTriggerType.FallingFast:
      return {
        name: "Falling Fast",
        description: "Glucose falling rapidly",
        threshold: 3, // mg/dL per minute
        soundId: "alert",
        flashColor: "var(--primary)",
        snoozeDefault: 15,
        priority: AlarmPriority.High,
      };
    case AlarmTriggerType.StaleData:
      return {
        name: "Stale Data",
        description: "No new readings received",
        threshold: 15, // minutes
        soundId: "alert",
        flashColor: "var(--muted-foreground)",
        snoozeDefault: 30,
        priority: AlarmPriority.Normal,
      };
    case AlarmTriggerType.ForecastLow:
      return {
        name: "Forecast Low",
        description: "Predicted to go low soon",
        threshold: 80,
        soundId: "alarm-low",
        flashColor: "var(--glucose-low)",
        snoozeDefault: 15,
        priority: AlarmPriority.High,
        forecastLeadTimeMinutes: 30,
      };
    case AlarmTriggerType.Custom:
      return {
        name: "Custom Alarm",
        description: "Custom glucose range alert",
        threshold: 100,
        soundId: "alarm-default",
        flashColor: "var(--primary)",
        snoozeDefault: 30,
        priority: AlarmPriority.Normal,
      };
    default:
      return {
        name: "High",
        description: "Above target range",
        threshold: 180,
        soundId: "alarm-high",
        flashColor: "var(--glucose-high)",
        snoozeDefault: 30,
        priority: AlarmPriority.Normal,
      };
  }
}
