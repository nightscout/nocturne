import { CompletionReason, TrackerCategory } from "#lib/api/index.js";

function completionReasonLabels(): Record<CompletionReason, string> {
  return {
    [CompletionReason.Completed]: "Completed",
    [CompletionReason.Expired]: "Expired",
    [CompletionReason.Other]: "Other",
    [CompletionReason.Failed]: "Failed",
    [CompletionReason.FellOff]: "Fell off",
    [CompletionReason.ReplacedEarly]: "Replaced early",
    [CompletionReason.Empty]: "Empty",
    [CompletionReason.Refilled]: "Refilled",
    [CompletionReason.Attended]: "Attended",
    [CompletionReason.Rescheduled]: "Rescheduled",
    [CompletionReason.Cancelled]: "Canceled",
    [CompletionReason.Missed]: "Missed",
  };
}

export function completionReasonLabel(reason: CompletionReason): string {
  return completionReasonLabels()[reason];
}

const GENERAL = [
  CompletionReason.Completed,
  CompletionReason.Failed,
  CompletionReason.Expired,
  CompletionReason.Other,
];
const CONSUMABLE = [CompletionReason.FellOff, CompletionReason.ReplacedEarly];

/** The reasons a person can give for the end of a run of this category. */
export function completionReasonsFor(category?: TrackerCategory): CompletionReason[] {
  switch (category) {
    case TrackerCategory.Reservoir:
      return [CompletionReason.Empty, CompletionReason.Refilled, ...GENERAL];
    case TrackerCategory.Appointment:
      return [
        CompletionReason.Attended,
        CompletionReason.Rescheduled,
        CompletionReason.Cancelled,
        CompletionReason.Missed,
        ...GENERAL,
      ];
    case TrackerCategory.Sensor:
    case TrackerCategory.Cannula:
    case TrackerCategory.Consumable:
      return [...CONSUMABLE, ...GENERAL];
    case TrackerCategory.Pod:
      return [...CONSUMABLE, CompletionReason.Empty, ...GENERAL];
    default:
      return GENERAL;
  }
}
