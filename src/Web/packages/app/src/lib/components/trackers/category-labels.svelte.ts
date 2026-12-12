import { TrackerCategory } from "#lib/api/index.js";

function categoryLabels(): Record<TrackerCategory, string> {
  return {
    [TrackerCategory.Consumable]: "Consumable",
    [TrackerCategory.Reservoir]: "Reservoir",
    [TrackerCategory.Appointment]: "Appointment",
    [TrackerCategory.Reminder]: "Reminder",
    [TrackerCategory.Custom]: "Custom",
    [TrackerCategory.Sensor]: "Sensor",
    [TrackerCategory.Cannula]: "Cannula",
    [TrackerCategory.Battery]: "Battery",
    [TrackerCategory.Pod]: "Pod",
  };
}

export function trackerCategoryLabel(category: TrackerCategory): string {
  return categoryLabels()[category];
}
