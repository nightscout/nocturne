import { knownPlanIds, readPlanFragment, type PlanProductId } from "#lib/constants/setup-plan.js";

const PLAN_KEY = "nocturne.setup.plan";

export interface HeldPlan {
  ids: PlanProductId[];
  /** The owner of the site said yes. */
  accepted: boolean;
}

/** The plan of a tab whose browser stores nothing. It does not outlive the page. */
let unstored: HeldPlan | null = null;

export function readPlan(): HeldPlan | null {
  try {
    const stored: unknown = JSON.parse(sessionStorage.getItem(PLAN_KEY) ?? "null");
    if (!stored || typeof stored !== "object" || !("ids" in stored)) return unstored;
    const ids = Array.isArray(stored.ids) ? knownPlanIds(stored.ids) : [];
    return ids.length > 0
      ? { ids, accepted: "accepted" in stored && stored.accepted === true }
      : null;
  } catch {
    return unstored;
  }
}

export function writePlan(plan: HeldPlan | null): void {
  unstored = null;
  try {
    if (plan) sessionStorage.setItem(PLAN_KEY, JSON.stringify(plan));
    else sessionStorage.removeItem(PLAN_KEY);
  } catch {
    unstored = plan;
  }
}

/**
 * Takes a plan out of the address and holds it in this tab. A sign-in leaves the page, and with a
 * provider the site, so the plan must wait somewhere that no server, address or other tab sees.
 *
 * It runs on every page: a browser carries the fragment over a redirect, so a signed-out visitor to
 * `/setup` has it on the sign-in page, whose address goes on to the provider.
 *
 * @returns Whether the address had a plan
 */
export function takePlanFromAddress(): boolean {
  const ids = readPlanFragment(window.location.hash ?? "");
  if (!ids) return false;
  const { pathname, search } = window.location;
  window.history.replaceState(window.history.state, "", `${pathname}${search}`);
  if (ids.length > 0) writePlan({ ids, accepted: false });
  return true;
}

/** The yes was for the person who signed out. A plan that nobody answered waits for the next one. */
export function forgetAcceptedPlan(): void {
  if (readPlan()?.accepted) writePlan(null);
}
