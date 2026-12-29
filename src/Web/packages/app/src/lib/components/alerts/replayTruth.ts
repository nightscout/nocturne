import type { ConditionTruthLog, TruthPoint } from "@nocturne/api-client";
import { childrenOf, type ConditionNode } from "./types";

/**
 * Each condition of `tree` to its node id in `AlertReplayResult.truthsByRule`: its place in
 * pre-order (docs/alerts/engine-semantics.md §2.2). `tree` has to be the one the replay ran, as a
 * rule is stored, not as the editor holds it.
 */
export function assignNodeIds(tree: ConditionNode): Map<ConditionNode, number> {
  const ids = new Map<ConditionNode, number>();
  const visit = (node: ConditionNode): void => {
    ids.set(node, ids.size);
    childrenOf(node).forEach(visit);
  };
  visit(tree);
  return ids;
}

/** What the replay says of the truth of each condition of each rule. */
export class TruthLog {
  constructor(private readonly byRule: Record<string, ConditionTruthLog[] | undefined>) {}

  /**
   * Whether the condition was true at the last evaluation up to `atMs`. Node 0 is the rule itself.
   * False also for a truth that is unknown, and for a condition the replay did not evaluate.
   */
  isTrue(ruleId: string, nodeId: number | undefined, atMs: number): boolean {
    const log = this.byRule[ruleId]?.find((l) => l.nodeId === nodeId);
    return log?.points?.findLast((p: TruthPoint) => (p.atMs ?? Infinity) <= atMs)?.value === true;
  }
}
