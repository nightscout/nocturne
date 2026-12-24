import { getContext, setContext, untrack } from "svelte";
import type {
  CoachGates,
  CoachLabels,
  CoachMarkAdapter,
  DismissOptions,
  MarkRegistration,
  MarkState,
  MarkStatus,
  SequenceConfig,
} from "./types.js";
import {
  selectActiveMark,
  isForAudience,
  isPrerequisiteMet,
  sequenceProgress,
  type SelectionResult,
} from "./sequencing.js";

const COACH_CONTEXT_KEY = "nocturne:coach:mark-context";
const DISABLED_STORAGE_KEY = "nocturne:coach-marks-disabled";

function readDisabledFlag(): boolean {
  if (typeof localStorage === "undefined") return false;
  try {
    return localStorage.getItem(DISABLED_STORAGE_KEY) === "true";
  } catch {
    return false;
  }
}

function writeDisabledFlag(value: boolean): void {
  if (typeof localStorage === "undefined") return;
  try {
    if (value) localStorage.setItem(DISABLED_STORAGE_KEY, "true");
    else localStorage.removeItem(DISABLED_STORAGE_KEY);
  } catch {
    // storage full or unavailable — silently ignore
  }
}

/**
 * Mark states keyed by mark key. `$state` does not proxy a Map, so the context replaces the map
 * whole on every change rather than mutating it; these helpers build each one.
 */
type MarkStates = ReadonlyMap<string, MarkState>;

const noMarkStates = (): MarkStates => new Map();

const indexMarkStates = (states: MarkState[]): MarkStates =>
  new Map(states.map((state) => [state.markKey, state]));

const withMarkState = (states: MarkStates, state: MarkState): MarkStates =>
  new Map([...states, [state.markKey, state]]);

const overlaidMarkStates = (base: MarkStates, newer: MarkStates): MarkStates =>
  new Map([...base, ...newer]);

/** Mark key to the sequence it is a step of. */
const indexSequences = (sequences: SequenceConfig): ReadonlyMap<string, string> =>
  new Map(
    Object.entries(sequences).flatMap(([name, seq]) =>
      seq.steps.map((step): [string, string] => [step, name])
    )
  );

const nowIso = () => new Date().toISOString();

export class CoachMarkContext {
  private adapter: CoachMarkAdapter;
  labels: CoachLabels;
  private sequences: SequenceConfig;
  private settleDelay: number;
  private seenDwellMs: number;
  private gates: () => CoachGates;
  private audience: () => string | undefined;
  private _keyToSequence: ReadonlyMap<string, string>;

  private _states = $state<MarkStates>(noMarkStates());
  private _registrations = $state<MarkRegistration[]>([]);
  private _activeSelection = $state<SelectionResult | null>(null);
  private _settleTimer: ReturnType<typeof setTimeout> | null = null;
  private _initialized = $state(false);

  private _forcedSequence = $state<string | null>(null);
  /**
   * The steps a replay has still to show, in order. A replay walks every step whatever its status
   * and skips one whose target is not on the page, where a forced start waits for it to mount.
   */
  private _replayQueue: string[] | null = null;
  private _quietUntilNavigation = $state(false);
  private _disabled = $state(false);
  private _held = $state(false);
  private _settled = $state(false);

  /** The selection on screen: a held context keeps an organic selection but shows nothing of it. */
  private _shownSelection = $derived(
    this._held && !this.isForcedSelection(this._activeSelection) ? null : this._activeSelection
  );
  activeKey = $derived(this._shownSelection?.key ?? null);
  activeStep = $derived(this._shownSelection?.step ?? null);

  /**
   * Whether an organic mark is waiting to be shown on this page: the one selection would pick now.
   * Read whether or not the context is held, so a host can decide when to release it.
   */
  readonly pending: boolean;

  private _tipShown = $state(false);

  /**
   * Whether a tip is on screen. A step can be active with its target out of view, as on a phone
   * where the target is collapsed away, and then shows nothing.
   */
  get tipShown(): boolean {
    return this._tipShown;
  }

  /**
   * Whether the marks have the floor: a mark is selected, shown or waiting for its target to come
   * on screen, or a started run that is not start-only is waiting for its next step to mount.
   */
  get busy(): boolean {
    return (
      this._activeSelection !== null || (this._forcedSequence !== null && !this.isStartOnlyRun())
    );
  }

  /**
   * Whether `pending` can be trusted: the stored states have loaded, or failed to, and the marks on
   * the page have had one settle delay to mount.
   */
  get settled(): boolean {
    return this._settled;
  }

  get held(): boolean {
    return this._held;
  }

  /**
   * Holds back organic marks for a host that has something else on screen. While held nothing is
   * selected, and a selected organic mark stays selected but is not shown, so it comes back on
   * release without having been marked seen. A started run or a replay is not held: the reader
   * asked for it.
   */
  setHeld(value: boolean): void {
    if (this._held === value) return;
    this._held = value;
    if (!value) this.scheduleSelection();
  }

  /** Called by the popover as its tip comes on screen and goes. */
  setTipShown(shown: boolean): void {
    this._tipShown = shown;
  }

  constructor(
    adapter: CoachMarkAdapter,
    labels: CoachLabels,
    sequences: SequenceConfig = {},
    settleDelay = 500,
    seenDwellMs = 2000,
    gates: () => CoachGates = () => ({}),
    audience: () => string | undefined = () => undefined
  ) {
    this.adapter = adapter;
    this.labels = $state.raw(labels);
    this.sequences = sequences;
    this.settleDelay = settleDelay;
    this.seenDwellMs = seenDwellMs;
    this.gates = gates;
    this.audience = audience;

    this.pending = $derived(
      this._initialized &&
        !this._disabled &&
        !this._quietUntilNavigation &&
        selectActiveMark(
          this._states,
          this._registrations,
          this.sequences,
          this.gates(),
          this.audience()
        ) !== null
    );

    this._keyToSequence = indexSequences(sequences);
    // Read here rather than in initialize: marks register before the provider mounts, and a
    // switch read late lets their first visibility pass draw a dot the reader turned off.
    this._disabled = readDisabledFlag();
  }

  async initialize(): Promise<void> {
    let states: MarkState[];
    try {
      states = await this.adapter.fetchAll();
    } catch (err) {
      // Left uninitialised, every mark stays ineligible: without the stored states there is no
      // telling which tips the reader has already finished.
      console.error("[coach] Failed to load coach mark states:", err);
      this._settled = true;
      return;
    }
    // Marks can complete before the fetch lands; those writes are newer than the response.
    this._states = overlaidMarkStates(indexMarkStates(states), this._states);
    this._initialized = true;
    setTimeout(() => (this._settled = true), this.settleDelay);
    this.scheduleSelection();
  }

  get disabled(): boolean {
    return this._disabled;
  }

  setDisabled(value: boolean): void {
    this._disabled = value;
    writeDisabledFlag(value);
    if (value) {
      this._activeSelection = null;
      this._forcedSequence = null;
      this._replayQueue = null;
      if (this._settleTimer) {
        clearTimeout(this._settleTimer);
        this._settleTimer = null;
      }
    } else {
      this.scheduleSelection();
    }
  }

  register(registration: MarkRegistration): () => void {
    this._registrations = untrack(() => [...this._registrations, registration]);
    this.scheduleSelection();

    // If a forced sequence is active and this key belongs to it, try advancing
    if (this._forcedSequence) {
      const seq = this.sequences[this._forcedSequence];
      if (seq && seq.steps.includes(registration.key) && !this._activeSelection) {
        this.activateNextForcedStep();
      }
    }

    return () => {
      this._registrations = untrack(() =>
        this._registrations.filter(
          (r) =>
            !(
              r.key === registration.key &&
              r.step === registration.step &&
              r.element === registration.element
            )
        )
      );
      this.scheduleSelection();
      // Deferred so an attachment that re-runs, tearing down and registering again in one flush,
      // keeps its mark up.
      queueMicrotask(() => this.releaseUnmountedSelection());
    };
  }

  activate(key: string, step: number): void {
    // The hotspot dot is the only caller, and it decides what to raise from state that can have
    // moved on since the dot was last drawn — so the same eligibility its visibility reflects is
    // enforced here rather than at the click. `isMarkEligible` also carries the kill switch, which
    // this path would otherwise walk straight past.
    const status = this.getStatus(key);
    if (status === "completed" || status === "dismissed") return;
    if (!this.isMarkEligible(key)) return;

    if (this._activeSelection && this._activeSelection.key !== key) {
      this.markSeen(this._activeSelection.key);
    }
    this._activeSelection = { key, step };
  }

  dismiss(key: string, options?: DismissOptions): void {
    const runSteps = this._forcedSequence
      ? (this._replayQueue ?? this.sequences[this._forcedSequence]?.steps)
      : undefined;
    if (runSteps?.includes(key)) {
      // Dismissing any step in a forced sequence dismisses ALL remaining unseen/seen steps
      for (const stepKey of runSteps) {
        const status = this.getStatus(stepKey);
        if (status === "unseen" || status === "seen") {
          this.updateStatus(stepKey, "dismissed");
        }
      }
      this._activeSelection = null;
      this.onForcedSequenceComplete();
      if (options?.quiet) this._quietUntilNavigation = true;
      return;
    }

    this.updateStatus(key, "dismissed");

    // If this mark belongs to a sequence, dismiss all remaining unseen/seen steps
    // so the next step doesn't auto-show on the next load or selection cycle.
    const seqName = this._keyToSequence.get(key);
    if (seqName) {
      const seq = this.sequences[seqName];
      if (seq) {
        for (const stepKey of seq.steps) {
          if (stepKey === key) continue;
          const status = this.getStatus(stepKey);
          if (status === "unseen" || status === "seen") {
            this.updateStatus(stepKey, "dismissed");
          }
        }
      }
    }

    this._activeSelection = null;
    if (options?.quiet || (seqName && this.sequences[seqName]?.quietOnDismiss)) {
      this._quietUntilNavigation = true;
    }
    // A mark outside the forced run, raised from its dot, leaves the run going.
    if (this._forcedSequence) this.selectNow();
    else this.scheduleSelection();
  }

  complete(key: string): void {
    const wasActive = this._activeSelection?.key === key;
    this.updateStatus(key, "completed");
    if (wasActive && this._replayQueue?.[0] === key) this._replayQueue.shift();

    // `completedWhen` and `completeOn` complete marks in the background; one that is not the
    // mark on screen must not replace it.
    if (this._activeSelection && !wasActive) return;
    if (wasActive) this._activeSelection = null;

    // Recording progress is worth doing even with the marks switched off, but choosing the next
    // one is not: the paths below assign _activeSelection directly, so the kill switch has to be
    // honoured here as well as in scheduleSelection.
    if (this._disabled || !this._initialized) return;

    // Select the next mark immediately rather than via scheduleSelection so that
    // _activeSelection goes from the old key → new key in the same synchronous
    // execution. Svelte batches the two writes and the overlay never unmounts
    // between consecutive coachmarks (no flash). The settle delay is only needed
    // during initial registration when marks may still be mounting.
    this.selectNow();
  }

  /**
   * The forced run's next mounted step; failing that, an organic mark, unless a forced run that is
   * not start-only holds the floor or the marks are quiet.
   */
  private selectNow(): void {
    if (this._forcedSequence) {
      this.activateNextForcedStep();
      if (this._activeSelection || !this.isStartOnlyRun()) return;
    }
    if (this._quietUntilNavigation || this._held) return;
    this._activeSelection = selectActiveMark(
      this._states,
      this._registrations,
      this.sequences,
      this.gates(),
      this.audience()
    );
  }

  markSeen(key: string): void {
    const state = this._states.get(key);
    if (!state || state.status === "unseen") {
      this.updateStatus(key, "seen");
    }
  }

  getStatus(key: string): MarkStatus {
    return this._states.get(key)?.status ?? "unseen";
  }

  isMarkEligible(key: string): boolean {
    // The kill switch has to reach the hotspot dots too, not just the popovers: a mark that stays
    // eligible while disabled leaves its dot drawn over the UI. Until the stored states arrive every
    // mark reads as unseen, so the same holds before initialisation.
    if (this._disabled || !this._initialized) return false;

    const seqName = this._keyToSequence.get(key);
    if (!seqName) return true; // standalone marks are always eligible

    const seq = this.sequences[seqName];
    if (!isForAudience(seq, this.audience())) return false;
    if (seq.startOnly) return this._forcedSequence === seqName;
    if (
      seq.prerequisite &&
      !isPrerequisiteMet(seq.prerequisite, this.sequences, this._states, this.gates())
    ) {
      return false;
    }

    return true;
  }

  /** Whether the sequence exists and is written for the reader on this page. */
  isSequenceForReader(name: string): boolean {
    const seq = this.sequences[name];
    return seq !== undefined && isForAudience(seq, this.audience());
  }

  inSameSequence(a: string, b: string): boolean {
    const seqName = this._keyToSequence.get(a);
    return seqName !== undefined && seqName === this._keyToSequence.get(b);
  }

  getSequenceProgress(seqName: string): { completed: number; total: number } {
    return sequenceProgress(seqName, this.sequences, this._states);
  }

  getMountedSteps(key: string): MarkRegistration[] {
    return this._registrations.filter((r) => r.key === key).sort((a, b) => a.step - b.step);
  }

  get seenDwell(): number {
    return this.seenDwellMs;
  }

  /** Force-activate a named sequence, overriding quiet mode if set. */
  startSequence(name: string): void {
    if (this._disabled) return;
    if (!this.sequences[name]) {
      console.warn(`[coach] Sequence "${name}" not found.`);
      return;
    }
    if (!this.isSequenceForReader(name)) return;

    this._forcedSequence = name;
    this._replayQueue = null;
    // Intentionally overrides quiet mode — a new forced sequence always wins
    this._quietUntilNavigation = false;
    this._activeSelection = null;
    this.activateNextForcedStep();
  }

  /**
   * Shows sequences again, one after the other, from their first steps, finished steps included,
   * for a reader who asks to see them. Only the steps whose targets are on the page are shown. Only
   * the first sequence's `completesKeys` apply.
   */
  replaySequence(...names: string[]): void {
    if (this._disabled || names.length === 0) return;
    const missing = names.find((name) => !this.sequences[name]);
    if (missing !== undefined) {
      console.warn(`[coach] Sequence "${missing}" not found.`);
      return;
    }
    if (!names.every((name) => this.isSequenceForReader(name))) return;

    if (this._activeSelection) this.markSeen(this._activeSelection.key);
    this._forcedSequence = names[0];
    this._replayQueue = names.flatMap((name) => this.sequences[name].steps);
    this._quietUntilNavigation = false;
    this._activeSelection = null;
    this.activateNextForcedStep();
  }

  clearQuiet(): void {
    this._quietUntilNavigation = false;
    if (!this.isStartOnlyRun()) {
      this._forcedSequence = null;
      this._replayQueue = null;
    }
    this.scheduleSelection();
  }

  async resetAll(): Promise<void> {
    if (this.adapter.deleteAll) {
      await this.adapter.deleteAll();
    }
    this._states = noMarkStates();
    this._activeSelection = null;
    this._forcedSequence = null;
    this._replayQueue = null;
    this._quietUntilNavigation = false;
    this.scheduleSelection();
  }

  /**
   * Drops the selection once its mark has no element left on the page. Left in place, an active key
   * with nothing to show blocks every later selection until reload, and raises the old tip again
   * whenever its page is revisited.
   */
  private releaseUnmountedSelection(): void {
    const active = this._activeSelection;
    if (!active || this._registrations.some((r) => r.key === active.key)) return;

    this._activeSelection = null;
    if (this._forcedSequence) this.selectNow();
    else this.scheduleSelection();
  }

  /** Whether the selection is a step of the started run or the replay, which a hold does not hide. */
  private isForcedSelection(selection: SelectionResult | null): boolean {
    if (!selection || !this._forcedSequence) return false;
    const steps = this._replayQueue ?? this.sequences[this._forcedSequence]?.steps;
    return steps?.includes(selection.key) ?? false;
  }

  /**
   * A started run of a `startOnly` sequence, which navigation does not end; a replay of one does
   * end.
   */
  private isStartOnlyRun(): boolean {
    return (
      this._forcedSequence !== null &&
      this._replayQueue === null &&
      this.sequences[this._forcedSequence]?.startOnly === true
    );
  }

  private activateNextForcedStep(): void {
    if (!this._forcedSequence) return;

    const seq = this.sequences[this._forcedSequence];
    if (!seq) return;

    if (this._replayQueue) {
      while (this._replayQueue.length > 0) {
        const [first] = this.getMountedSteps(this._replayQueue[0]);
        if (first) {
          this._activeSelection = { key: first.key, step: first.step };
          return;
        }
        this._replayQueue.shift();
      }
      this.onForcedSequenceComplete();
      return;
    }

    // A step whose element is not on the page is passed over, not waited on: some are mounted
    // only conditionally (a chart hidden behind an empty state), and waiting on one strands the
    // rest of the tour. It stays unseen, and register() raises it if it mounts later.
    let awaitingMount = false;
    for (const stepKey of seq.steps) {
      const status = this.getStatus(stepKey);
      if (status === "completed" || status === "dismissed") continue;

      const stepRegistrations = this._registrations
        .filter((r) => r.key === stepKey)
        .sort((a, b) => a.step - b.step);

      if (stepRegistrations.length === 0) {
        awaitingMount = true;
        continue;
      }

      this._activeSelection = { key: stepKey, step: stepRegistrations[0].step };
      return;
    }

    if (!awaitingMount) this.onForcedSequenceComplete();
  }

  private onForcedSequenceComplete(): void {
    if (!this._forcedSequence) return;

    const seq = this.sequences[this._forcedSequence];

    // Cross-complete keys from completesKeys
    if (seq?.completesKeys) {
      for (const key of seq.completesKeys) {
        const status = this.getStatus(key);
        if (status !== "completed" && status !== "dismissed") {
          this.updateStatus(key, "completed");
        }
      }
    }

    this._quietUntilNavigation = true;
    this._forcedSequence = null;
    this._replayQueue = null;
    this._activeSelection = null;
  }

  private updateStatus(key: string, status: MarkStatus): void {
    const existing = this._states.get(key);
    const now = nowIso();

    const updated: MarkState = {
      id: existing?.id ?? "",
      markKey: key,
      status,
      seenAt: status === "seen" && !existing?.seenAt ? now : (existing?.seenAt ?? null),
      completedAt:
        (status === "completed" || status === "dismissed") && !existing?.completedAt
          ? now
          : (existing?.completedAt ?? null),
    };

    this._states = withMarkState(this._states, updated);

    // Fire and forget — optimistic
    this.adapter.update(key, status).catch((err) => {
      console.error(`[coach] Failed to persist status update for "${key}" to "${status}":`, err);
    });
  }

  private scheduleSelection(): void {
    if (!this._initialized) return;
    if (this._disabled) return;
    if (this._quietUntilNavigation) return;
    if (this._forcedSequence && !this.isStartOnlyRun()) return;
    if (this._settleTimer) clearTimeout(this._settleTimer);
    this._settleTimer = setTimeout(() => {
      // Any of the guards above can have changed while the timer ran.
      if (this._activeSelection || this._disabled || this._quietUntilNavigation) return;
      if (this._forcedSequence && !this.isStartOnlyRun()) return;
      this.selectNow();
    }, this.settleDelay);
  }
}

export function createCoachMarkContext(
  adapter: CoachMarkAdapter,
  labels: CoachLabels,
  sequences: SequenceConfig = {},
  settleDelay = 500,
  seenDwellMs = 2000,
  gates: () => CoachGates = () => ({}),
  audience: () => string | undefined = () => undefined
): CoachMarkContext {
  const ctx = new CoachMarkContext(
    adapter,
    labels,
    sequences,
    settleDelay,
    seenDwellMs,
    gates,
    audience
  );
  setContext(COACH_CONTEXT_KEY, ctx);
  return ctx;
}

export function getCoachMarkContext(): CoachMarkContext {
  return getContext<CoachMarkContext>(COACH_CONTEXT_KEY);
}
