import type { PlanProductId } from "#lib/constants/setup-plan.js";
import { readPlan, takePlanFromAddress, writePlan, type HeldPlan } from "./plan-storage.js";

const NONE: ReadonlySet<PlanProductId> = new Set();

class GuidePlan {
  #held = $state.raw<HeldPlan | null>(null);

  /** A plan that waits for the owner's answer. */
  readonly asked = $derived(this.#held && !this.#held.accepted ? this.#held.ids : null);
  /** The products of a plan that the owner said yes to. */
  readonly accepted: ReadonlySet<PlanProductId> = $derived(
    this.#held?.accepted ? new Set(this.#held.ids) : NONE
  );

  /** Call it from `onMount`: the server does not know the plan, so the first render has none. */
  restore() {
    this.#held = readPlan();
  }

  accept() {
    this.#hold(this.#held && { ...this.#held, accepted: true });
  }

  discard() {
    this.#hold(null);
  }

  #hold(plan: HeldPlan | null) {
    this.#held = plan;
    writePlan(plan);
  }
}

export const guidePlan = new GuidePlan();

/**
 * Takes the plan of this page's address, and of a plan link opened in this tab later. The router
 * copies the address on `popstate`, so this must listen to the same event, and before the router.
 */
export function watchPlanLinks() {
  takePlanFromAddress();
  window.addEventListener("popstate", () => {
    if (takePlanFromAddress()) guidePlan.restore();
  });
}
