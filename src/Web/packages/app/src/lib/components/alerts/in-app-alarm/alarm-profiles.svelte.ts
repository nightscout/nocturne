import {
  getAlarmConfiguration,
  getEffectiveAlarm,
} from "#lib/api/generated/uiSettings.generated.remote.js";
import { AlarmUrgency, type AlarmProfileConfiguration } from "#lib/api/index.js";

/**
 * The alarm configuration, with the profile the server plays for each urgency that has no stored
 * profile. Call it while a component initialises.
 */
export function useAlarmProfiles() {
  const configQuery = getAlarmConfiguration();
  const urgentQuery = getEffectiveAlarm({ urgency: AlarmUrgency.Urgent });
  const warningQuery = getEffectiveAlarm({ urgency: AlarmUrgency.Warning });

  const stored = $derived(configQuery.current?.profiles ?? []);
  const defaults = $derived(
    [urgentQuery.current, warningQuery.current]
      .filter((alarm) => alarm && !alarm.hasStoredProfile)
      .map((alarm) => alarm?.profile)
      .filter(
        (profile): profile is AlarmProfileConfiguration =>
          !!profile && !stored.some((s) => s.id === profile.id)
      )
  );

  return {
    configQuery,
    get config() {
      return configQuery.current;
    },
    get stored() {
      return stored;
    },
    get defaults() {
      return defaults;
    },
    get defaultsError() {
      return urgentQuery.error ?? warningQuery.error;
    },
    get all() {
      return [...stored, ...defaults];
    },
  };
}
