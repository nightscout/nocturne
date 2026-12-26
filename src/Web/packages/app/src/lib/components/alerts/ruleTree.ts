import {
  childrenOf,
  defaultPayload,
  marginPayload,
  type ConditionNode,
  type StateSpanCategory,
} from "./types";
import type { LeafKind } from "./factCatalog";

// All mutations operate in place on the Svelte 5 deep-proxy state passed in by
// the editor — RuleBuilder binds `node` and the proxy propagates child writes
// back to the parent. The functions here factor the mutation logic out of the
// component so they can be unit-tested against plain objects.

export function addLeaf(parent: ConditionNode, kind: LeafKind): void {
  if (!parent.composite) return;
  parent.composite.conditions.push(defaultPayload(kind));
}

/**
 * Sets the state each condition on another alert starts with, by its use. A rule that waits on the
 * other alert ("unless") asks whether it was delivered, since a silenced alert is still firing. Any
 * other use, such as an escalation, asks whether it is firing.
 *
 * @param waits Whether the node stands where its truth keeps the rule quiet: under an odd number of
 *   NOTs.
 */
export function suggestAlertStates(node: ConditionNode, waits: boolean): void {
  if (node.type === "not" && node.not) suggestAlertStates(node.not.child, !waits);
  else if (node.type === "sustained" && node.sustained)
    suggestAlertStates(node.sustained.child, waits);
  else if (node.type === "composite" && node.composite)
    node.composite.conditions.forEach((child) => suggestAlertStates(child, waits));
  else if (node.type === "alert_state" && node.alert_state) {
    const { state } = node.alert_state;
    if (state === "firing" || state === "delivered")
      node.alert_state.state = waits ? "delivered" : "firing";
  }
}

/** Whether a rule with this condition stays quiet while another alert is firing, silenced or not. */
export function waitsOnFiring(node: ConditionNode, waits = false): boolean {
  if (node.type === "not" && node.not) return waitsOnFiring(node.not.child, !waits);
  if (node.type === "sustained" && node.sustained)
    return waitsOnFiring(node.sustained.child, waits);
  if (node.type === "composite" && node.composite)
    return node.composite.conditions.some((child) => waitsOnFiring(child, waits));
  return waits && node.type === "alert_state" && node.alert_state?.state === "firing";
}

export function addGroup(parent: ConditionNode, operator: "and" | "or"): void {
  if (!parent.composite) return;
  const seed = defaultPayload("composite");
  if (seed.composite) seed.composite.operator = operator;
  parent.composite.conditions.push(seed);
}

export function removeChild(parent: ConditionNode, index: number): void {
  if (!parent.composite) return;
  parent.composite.conditions.splice(index, 1);
}

/**
 * Moves the child at `index` one place up (`-1`) or down (`1`) within its group: the reorder a
 * person does without a pointer. Out of range is a no-op.
 */
export function moveChild(parent: ConditionNode, index: number, delta: -1 | 1): void {
  if (!parent.composite) return;
  const conditions = parent.composite.conditions;
  const target = index + delta;
  if (index < 0 || index >= conditions.length || target < 0 || target >= conditions.length) return;
  const [moved] = conditions.splice(index, 1);
  conditions.splice(target, 0, moved);
}

export type WrapKind = "and" | "or" | "not" | "sustained";

/**
 * Wrap the child at `index` in a wrapper node, preserving the original as the wrapper's only child.
 * The original `_uid` stays on the inner node so the keyed each block doesn't collapse.
 */
export function wrapChild(parent: ConditionNode, index: number, wrapper: WrapKind): void {
  if (!parent.composite) return;
  const inner = parent.composite.conditions[index];
  if (!inner) return;
  let next: ConditionNode;
  if (wrapper === "not") {
    next = { ...defaultPayload("not"), not: { child: inner } };
  } else if (wrapper === "sustained") {
    clearMargins(inner);
    next = {
      ...defaultPayload("sustained"),
      sustained: { minutes: 15, child: inner },
    };
  } else {
    next = {
      ...defaultPayload("composite"),
      composite: { operator: wrapper, conditions: [inner] },
    };
  }
  parent.composite.conditions[index] = next;
}

/**
 * Inverse of {@link wrapChild}. If the child is a NOT, sustained, or single-child composite, replace
 * it with its inner node. Multi-child composites stay put — flattening would lose the sibling
 * conditions.
 */
export function unwrapChild(parent: ConditionNode, index: number): void {
  if (!parent.composite) return;
  const c = parent.composite.conditions[index];
  if (!c) return;
  if (c.type === "not" && c.not?.child) {
    parent.composite.conditions[index] = c.not.child;
  } else if (c.type === "sustained" && c.sustained?.child) {
    parent.composite.conditions[index] = c.sustained.child;
  } else if (c.type === "composite" && c.composite && c.composite.conditions.length === 1) {
    parent.composite.conditions[index] = c.composite.conditions[0];
  }
}

/** A NOT or "for at least" and what it is around. */
interface Wrapper {
  node: ConditionNode;
  child: ConditionNode;
}

function asWrapper(node: ConditionNode): Wrapper | undefined {
  const child =
    node.type === "not"
      ? node.not?.child
      : node.type === "sustained"
        ? node.sustained?.child
        : undefined;
  return child ? { node, child } : undefined;
}

/** The NOT and "for at least" wrappers around a row's condition or group, the outermost first. */
export function rowWrappers(c: ConditionNode): ConditionNode[] {
  const wrappers: ConditionNode[] = [];
  for (let w = asWrapper(c); w; w = asWrapper(w.child)) wrappers.push(w.node);
  return wrappers;
}

/** The condition or group a row shows: the first node under its wrappers. */
export function rowLeafNode(c: ConditionNode): ConditionNode {
  let node = c;
  for (let w = asWrapper(c); w; w = asWrapper(w.child)) node = w.child;
  return node;
}

/** The kind of a row's condition, or `null` for a group, which has none. */
export function rowLeafKind(c: ConditionNode): LeafKind | null {
  const kind = rowLeafNode(c).type;
  if (kind === "composite" || kind === "not" || kind === "sustained") return null;
  return kind;
}

/** Removes every clear margin in `node`: a "for at least" around it refuses one. */
export function clearMargins(node: ConditionNode): void {
  const payload = marginPayload(node);
  if (payload?.clear_margin != null) payload.clear_margin = undefined;
  childrenOf(node).forEach(clearMargins);
}

/** Eyebrow label for the row at `index` in a composite of `op`. */
export function eyebrow(index: number, op: "and" | "or"): string {
  if (index === 0) return "IF";
  return op === "and" ? "AND" : "OR";
}

/** A state a "State active" condition reads; no `state` reads any state of the category. */
export interface ReadState {
  category: StateSpanCategory;
  state?: string;
}

/** The states that the "State active" conditions of `trees` read. */
export function statesRead(trees: readonly (ConditionNode | null | undefined)[]): ReadState[] {
  const found: ReadState[] = [];
  const visit = (node: ConditionNode): void => {
    const { category, state } = node.state_span_active ?? {};
    if (node.type === "state_span_active" && category)
      found.push({ category, state: state ?? undefined });
    childrenOf(node).forEach(visit);
  };
  for (const tree of trees) if (tree) visit(tree);
  return found;
}
