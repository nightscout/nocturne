import type { AvailableConnector, DataSourceInfo } from "#lib/api/index.js";
import type { PlanProductId } from "#lib/constants/setup-plan.js";
import { PLAN_MEANING, type PlanMeaning, type PlanStage } from "./plan-meaning.svelte.js";

/**
 * The connectors and apps that already bring data in. Readings that a connector copied name the app
 * that first made them, but that app itself does not send to this site.
 */
export function connectedSources(
  connectors: readonly AvailableConnector[],
  dataSources: readonly DataSourceInfo[]
): ReadonlySet<string> {
  return new Set([
    ...connectors.filter((c) => c.isConfigured).map((c) => (c.id ?? "").toLowerCase()),
    ...dataSources.filter((s) => !s.connectorId).map((s) => (s.sourceType ?? "").toLowerCase()),
  ]);
}

export interface PlanParts {
  /** Setup still has a mark for these that the person can reach. */
  marked: PlanProductId[];
  connected: PlanProductId[];
  /** Setup has no step for these, so they stay with the guide. */
  guide: PlanProductId[];
}

/** @param connected From {@link connectedSources}; empty where it is not known yet */
export function planParts(
  ids: Iterable<PlanProductId>,
  stage: PlanStage,
  connected: ReadonlySet<string>
): PlanParts {
  const parts: PlanParts = { marked: [], connected: [], guide: [] };
  for (const id of ids) {
    const { kind } = PLAN_MEANING[id];
    if (connected.has(id)) parts.connected.push(id);
    else if (kind === "later" || (kind === "migration" && stage === "hub")) parts.guide.push(id);
    else parts.marked.push(id);
  }
  return parts;
}

export const ofKind = (ids: readonly PlanProductId[], ...kinds: PlanMeaning["kind"][]) =>
  ids.filter((id) => kinds.includes(PLAN_MEANING[id].kind));

/** Where a person in the first run finds the next marks, or null when no mark is left. */
export type NextMark =
  | { at: "step"; step: number; ids: PlanProductId[] }
  /** The setup list that follows the first run. */
  | { at: "list"; ids: PlanProductId[] };

export interface PlanSteps {
  current: number;
  /** The step that asks for the path. */
  path: number;
  /** The step that connects Nightscout. Only the Nightscout path has it, and it has no source step. */
  connect: number | null;
  /** The step that lists the data sources. */
  source: number | null;
  /** The source whose own step is on the screen. */
  configuring: string | null;
}

export function nextMark(marked: readonly PlanProductId[], steps: PlanSteps): NextMark | null {
  const { current } = steps;
  const here = marked.filter((id) => id === steps.configuring);
  if (here.length > 0) return { at: "step", step: current, ids: here };

  const migration = ofKind(marked, "migration");
  const move = current > steps.path && steps.connect !== null ? steps.connect : steps.path;
  const toMove = { at: "step", step: move, ids: migration } as const;
  if (migration.length > 0 && current <= move) return toMove;

  const sources = ofKind(marked, "source");
  if (sources.length > 0 && steps.source !== null && current <= steps.source)
    return { at: "step", step: steps.source, ids: sources };

  const list = ofKind(marked, "source", "audience", "alert");
  if (list.length > 0) return { at: "list", ids: list };
  return migration.length > 0 ? toMove : null;
}
