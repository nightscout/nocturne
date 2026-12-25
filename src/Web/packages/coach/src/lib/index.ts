// @nocturne/coach: progressive disclosure system
export type {
  CoachGates,
  CoachLabels,
  CoachMarkAdapter,
  CoachMarkOptions,
  CoachMarkProviderOptions,
  CoachMarkStep,
  CoachNavigation,
  CoachRouter,
  DismissOptions,
  MarkRegistration,
  MarkState,
  MarkStatus,
  SequenceConfig,
  SequenceDefinition,
} from "./types.js";

export { default as CoachMarkProvider } from "./CoachMarkProvider.svelte";
export { coachmark } from "./coachmark.svelte.js";
export { CoachMarkContext, getCoachMarkContext, createCoachMarkContext } from "./context.svelte.js";
export { HistorySentinel } from "./history-sentinel.js";
export type { SentinelWindow } from "./history-sentinel.js";
export {
  selectActiveMark,
  isForAudience,
  isPrerequisiteMet,
  isSequenceDone,
  sequenceProgress,
} from "./sequencing.js";
export type { SelectionResult } from "./sequencing.js";
