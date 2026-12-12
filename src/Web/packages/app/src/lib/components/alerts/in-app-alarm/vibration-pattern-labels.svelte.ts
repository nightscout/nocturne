import { AlarmVibrationPattern } from "@nocturne/api-client";

/**
 * How each vibration pattern reads in a list. Built per call so wuchale reads them in the current
 * locale.
 */
function vibrationPatternLabels(): Record<AlarmVibrationPattern, string> {
  return {
    [AlarmVibrationPattern.Sound]: "Same as the sound",
    [AlarmVibrationPattern.Short]: "Short",
    [AlarmVibrationPattern.Long]: "Long",
    // @wc-include
    [AlarmVibrationPattern.Sos]: "SOS",
    [AlarmVibrationPattern.Continuous]: "Continuous",
  };
}

/** The vibration patterns a profile can choose, in the order the server declares them. */
export function vibrationPatternOptions(): { value: AlarmVibrationPattern; label: string }[] {
  const labels = vibrationPatternLabels();
  return Object.values(AlarmVibrationPattern).map((value) => ({ value, label: labels[value] }));
}
