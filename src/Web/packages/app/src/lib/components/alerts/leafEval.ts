import type {
  AlertRuleResponse,
  LeafTransitionLog as ApiLeafTransitionLog,
} from "@nocturne/api-client";
import { childrenOf, type ConditionNode } from "./types";

// ---------------------------------------------------------------------------
// Leaf identity
// ---------------------------------------------------------------------------

/**
 * Walks <paramref name="rule"/> in DFS pre-order and returns a Map from each leaf node's editor
 * `_uid` to its sequential integer id.
 *
 * Mirrors the engine's leaf ids (docs/alerts/engine-semantics.md §2.2):
 * <c>composite</c>/<c>not</c>/<c>sustained</c> are containers (no id), every other node type is a
 * leaf and gets the next id. The IDs returned here MUST line up with the ones the backend emits in
 * <c>AlertReplayResult.leafTransitionsByRule</c>.
 */
export function assignLeafIds(rule: ConditionNode): Map<string, number> {
  const out = new Map<string, number>();
  const state = { next: 0 };
  walk(rule, state, out);
  return out;
}

function isContainer(node: ConditionNode): boolean {
  return node.type === "composite" || node.type === "not" || node.type === "sustained";
}

function walk(node: ConditionNode, state: { next: number }, out: Map<string, number>): void {
  if (isContainer(node)) {
    for (const child of childrenOf(node)) walk(child, state, out);
    return;
  }
  const id = state.next++;
  if (node._uid) out.set(node._uid, id);
}

// ---------------------------------------------------------------------------
// Truth over time
// ---------------------------------------------------------------------------

/**
 * True, false, or `undefined` for unknown: a fact is missing, or nothing was evaluated yet
 * (docs/alerts/engine-semantics.md §2.4).
 */
export type Truth = boolean | undefined;

interface TruthStep {
  atMs: number;
  truth: Truth;
}

/** A truth over time: each step holds until the next one, and before the first it is unknown. */
type TruthSteps = readonly TruthStep[];

function truthAt(steps: TruthSteps, atMs: number): Truth {
  let lo = 0;
  let hi = steps.length;
  while (lo < hi) {
    const mid = (lo + hi) >>> 1;
    if (steps[mid].atMs <= atMs) lo = mid + 1;
    else hi = mid;
  }
  return lo === 0 ? undefined : steps[lo - 1].truth;
}

/**
 * What the replay endpoint says of each rule: when it was evaluated, and the sparse transition log
 * of its leaves, whose points are first-state-then-flip encoded, unknown included.
 */
export class LeafTransitionLog {
  private readonly byRuleLeaf = new Map<string, Map<number, TruthSteps>>();
  /** The first instant any rule was evaluated at. */
  readonly startMs: number = Number.POSITIVE_INFINITY;

  constructor(
    byRule: Record<string, ApiLeafTransitionLog[] | undefined>,
    private readonly evaluationsByRule: Record<string, number[] | undefined>
  ) {
    for (const [ruleId, logs] of Object.entries(byRule)) {
      const perLeaf = new Map<number, TruthSteps>();
      for (const log of logs ?? []) {
        if (log.leafId === undefined) continue;
        const steps = (log.points ?? []).flatMap((p): TruthStep[] =>
          p.atMs === undefined || p.value === undefined
            ? []
            : [{ atMs: p.atMs, truth: p.unknown ? undefined : p.value }]
        );
        steps.sort((a, b) => a.atMs - b.atMs);
        if (steps.length > 0) this.startMs = Math.min(this.startMs, steps[0].atMs);
        perLeaf.set(log.leafId, steps);
      }
      this.byRuleLeaf.set(ruleId, perLeaf);
    }
  }

  /** The leaf's truth as of `atMs`; unknown as well for a leaf the log does not hold. */
  valueAt(ruleId: string, leafId: number, atMs: number): Truth {
    return truthAt(this.stepsFor(ruleId, leafId) ?? [], atMs);
  }

  /** The instants the rule was evaluated at, ascending. */
  evaluationsOf(ruleId: string): readonly number[] {
    return this.evaluationsByRule[ruleId] ?? [];
  }

  /** `undefined` when the replay did not evaluate the leaf. */
  stepsFor(ruleId: string, leafId: number): TruthSteps | undefined {
    const steps = this.byRuleLeaf.get(ruleId)?.get(leafId);
    return steps?.length ? steps : undefined;
  }
}

// ---------------------------------------------------------------------------
// Rule composition
// ---------------------------------------------------------------------------

export interface RuleTruthsOptions {
  rules: readonly AlertRuleResponse[];
  /** The parsed condition tree of each rule; a rule without one is never true. */
  treeByRule: ReadonlyMap<string, ConditionNode>;
  /** `assignLeafIds` of each tree in `treeByRule`. */
  leafIdsByRule: ReadonlyMap<string, ReadonlyMap<string, number>>;
  log: LeafTransitionLog;
  /** The rules a person switched off here, so an `alert_state` condition never sees them fire. */
  disabledRuleIds: ReadonlySet<string>;
}

/**
 * The truth of every condition of every rule over a replay, NOT, groups and "for at least"
 * included, by the rules of docs/alerts/engine-semantics.md §2.4 and §3. The replay sends the truth
 * of each leaf only, and always of all the rules, so a rule switched off here is left out here.
 *
 * "For at least" becomes true at the first evaluation after its time is over, not between two: in a
 * gap between readings the engine does not evaluate a rule that reads only glucose.
 */
export class RuleTruths {
  private readonly byNode = new Map<ConditionNode, TruthSteps>();
  private readonly byRule = new Map<string, TruthSteps>();
  private readonly ruleById: ReadonlyMap<string, AlertRuleResponse>;

  constructor(private readonly options: RuleTruthsOptions) {
    this.ruleById = new Map(options.rules.flatMap((r) => (r.id ? [[r.id, r] as const] : [])));
    // All of it now rather than on demand, so a reactive caller depends on every field it reads.
    for (const ruleId of options.treeByRule.keys()) this.ofRule(ruleId);
  }

  /** The truth of a node of one of the trees at `atMs`. */
  at(node: ConditionNode, atMs: number): Truth {
    return truthAt(this.byNode.get(node) ?? [], atMs);
  }

  private ofRule(ruleId: string): TruthSteps {
    const known = this.byRule.get(ruleId);
    if (known) return known;
    // Read by a rule in a cycle of `alert_state` references, while this one is being worked out.
    this.byRule.set(ruleId, []);
    const tree = this.options.treeByRule.get(ruleId);
    const steps = tree ? this.ofNode(tree, ruleId) : [];
    this.byRule.set(ruleId, steps);
    return steps;
  }

  private ofNode(node: ConditionNode, ruleId: string): TruthSteps {
    const children = childrenOf(node)
      .filter(holdsLeaf)
      .map((child) => this.ofNode(child, ruleId));
    const steps = this.combine(node, children, ruleId);
    this.byNode.set(node, steps);
    return steps;
  }

  private combine(node: ConditionNode, children: TruthSteps[], ruleId: string): TruthSteps {
    switch (node.type) {
      case "composite":
        return ofGroup(children, node.composite?.operator === "or");
      case "not":
        return (children[0] ?? []).map(({ atMs, truth }) => ({
          atMs,
          truth: truth === undefined ? undefined : !truth,
        }));
      case "sustained":
        return heldFor(
          children[0] ?? [],
          node.sustained?.minutes ?? 0,
          this.options.log.evaluationsOf(ruleId)
        );
      default:
        return this.ofLeaf(node, ruleId);
    }
  }

  private ofLeaf(node: ConditionNode, ruleId: string): TruthSteps {
    const leafId = node._uid ? this.options.leafIdsByRule.get(ruleId)?.get(node._uid) : undefined;
    const logged = leafId === undefined ? undefined : this.options.log.stepsFor(ruleId, leafId);
    const target = node.alert_state?.alert_id;
    if (node.type !== "alert_state" || !target) return logged ?? [];
    // Whether the other alert reached somebody is not in its conditions, only in the replay's answer.
    if (node.alert_state?.state === "delivered" && !this.options.disabledRuleIds.has(target))
      return logged ?? [];
    // The engine's answer knows when the other alert really opened and closed.
    return logged && !this.readsDisabledRule(target)
      ? logged
      : heldFor(
          this.ofAlertState(target, node.alert_state?.state),
          node.alert_state?.for_minutes ?? 0,
          this.options.log.evaluationsOf(ruleId)
        );
  }

  /** Whether the rule, or one it reads through `alert_state`, is switched off. */
  private readsDisabledRule(ruleId: string, seen = new Set<string>()): boolean {
    if (this.options.disabledRuleIds.has(ruleId)) return true;
    if (seen.has(ruleId)) return false;
    seen.add(ruleId);
    const reads = (node: ConditionNode): boolean =>
      node.type === "alert_state"
        ? !!node.alert_state?.alert_id && this.readsDisabledRule(node.alert_state.alert_id, seen)
        : childrenOf(node).some(reads);
    const tree = this.options.treeByRule.get(ruleId);
    return tree !== undefined && reads(tree);
  }

  /**
   * Whether another alert is open, from its conditions alone: its hysteresis and auto-resolve are
   * not known here. A replayed alert is never acknowledged (§8).
   */
  private ofAlertState(ruleId: string, state: string | undefined): TruthSteps {
    const rule = this.ruleById.get(ruleId);
    // No alert is a state of its own, not a missing fact.
    const none: TruthSteps = [{ atMs: this.options.log.startMs, truth: false }];
    if (!rule || this.options.disabledRuleIds.has(ruleId) || state === "acknowledged") return none;
    let open = false;
    const steps = this.ofRule(ruleId).map(({ atMs, truth }) => {
      if (truth !== undefined) open = truth;
      else if (rule.onUnknown === "met") open = true;
      else if (rule.onUnknown === "not_met") open = false;
      return { atMs, truth: open };
    });
    return [...none, ...steps];
  }
}

/** The replay runs a rule without the groups the editor has left empty. */
function holdsLeaf(node: ConditionNode): boolean {
  return !isContainer(node) || childrenOf(node).some(holdsLeaf);
}

function ofGroup(children: readonly TruthSteps[], any: boolean): TruthSteps {
  const instants = [...new Set(children.flatMap((steps) => steps.map((s) => s.atMs)))];
  return instants
    .sort((a, b) => a - b)
    .map((atMs) => {
      const truths = children.map((steps) => truthAt(steps, atMs));
      if (truths.includes(any)) return { atMs, truth: any };
      return { atMs, truth: truths.includes(undefined) ? undefined : !any };
    });
}

/**
 * True from the first of `evaluations` at which `steps` has been true for `minutes`. An unknown
 * stretch is unknown and does not end the run; only false does.
 */
function heldFor(steps: TruthSteps, minutes: number, evaluations: readonly number[]): TruthSteps {
  const held: TruthStep[] = [];
  let since: number | undefined;
  for (const [i, { atMs, truth }] of steps.entries()) {
    if (truth === false) since = undefined;
    if (truth !== true) {
      held.push({ atMs, truth });
      continue;
    }
    since ??= atMs;
    if (held.at(-1)?.truth === true) continue;
    const fullAt = Math.max(since + minutes * 60_000, atMs);
    const next = steps[i + 1]?.atMs ?? Number.POSITIVE_INFINITY;
    const reached = evaluations.find((at) => at >= fullAt);
    if (reached !== atMs) held.push({ atMs, truth: false });
    if (reached !== undefined && reached < next) held.push({ atMs: reached, truth: true });
  }
  return held;
}
