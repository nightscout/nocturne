import type { AvailableConnector, DataSourceInfo } from "#lib/api/index.js";
import type { PlanProductId } from "#lib/constants/setup-plan.js";
import {
  coveredBy,
  findSourceFacts,
  onePath,
  type SourceRole,
} from "#lib/constants/setup-sources.js";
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
  /** An app of the plan already brings the data of these. */
  covered: { id: PlanProductId; by: PlanProductId }[];
  /**
   * These apps send to the person's Nightscout. With another address in such an app, Nightscout
   * gets nothing new, so the people who still look at it must move first, and only the guide does
   * that.
   */
  move: PlanProductId[];
  /** The rows of the setup list for these are done or set aside. */
  closed: PlanProductId[];
  /** Setup has no step for these, so they stay with the guide. */
  guide: PlanProductId[];
}

export interface PlanState {
  stage: PlanStage;
  /** From {@link connectedSources}. Empty where it is not known yet. */
  connected: ReadonlySet<string>;
  /** The person takes the Nightscout path, or has. A plan or a connection with it says the same. */
  nightscout?: boolean;
  /** The kinds whose row in the setup list is not open. */
  closed?: ReadonlySet<PlanMeaning["kind"]>;
}

const NIGHTSCOUT = "nightscout";

/** The apps of a plan and what they cover, by the rules of the guide. */
function coveredByApps(ids: readonly PlanProductId[]): PlanParts["covered"] {
  const withRole = (role: SourceRole) => ids.filter((id) => findSourceFacts(id)?.role === role);
  // Nightscout only passes on what the other sources bring, and no other source has the history of a
  // service that ends.
  const candidates = [...withRole("app"), ...withRole("account")].filter(
    (id) => id !== NIGHTSCOUT && !findSourceFacts(id)?.leadsTo
  );
  const glucose = onePath("glucose", candidates).by;
  const paths = {
    glucose,
    insulin: onePath("insulin", candidates).by,
    carbs: onePath("carbs", candidates).by,
  };
  const live = glucose !== null && !findSourceFacts(glucose)?.late ? glucose : null;
  return candidates.flatMap((id) => {
    const by = coveredBy(id, paths, live);
    // The link has no sensor and no pump, so it cannot say which of two accounts is enough.
    return by !== null && findSourceFacts(by)?.role === "app" ? [{ id, by }] : [];
  });
}

export function planParts(plan: Iterable<PlanProductId>, state: PlanState): PlanParts {
  const ids = [...plan];
  const { stage, connected, closed } = state;
  const fromNightscout = state.nightscout || connected.has(NIGHTSCOUT) || ids.includes(NIGHTSCOUT);
  const covered = coveredByApps(ids);
  const parts: PlanParts = {
    marked: [],
    connected: [],
    covered: [],
    move: [],
    closed: [],
    guide: [],
  };
  for (const id of ids) {
    const { kind } = PLAN_MEANING[id];
    const cover = covered.find((entry) => entry.id === id);
    if (connected.has(id)) parts.connected.push(id);
    else if (fromNightscout && findSourceFacts(id)?.role === "app") parts.move.push(id);
    else if (cover) parts.covered.push(cover);
    else if (kind === "later" || (kind === "migration" && stage === "hub")) parts.guide.push(id);
    else if (closed?.has(kind)) parts.closed.push(id);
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
