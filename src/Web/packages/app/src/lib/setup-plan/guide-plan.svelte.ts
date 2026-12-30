import { page } from "$app/state";
import type { PlanProductId } from "#lib/constants/setup-plan.js";
import { memberOwner } from "#lib/stores/member-storage.js";
import { readPlan, takePlanFromAddress, writePlan, type HeldPlan } from "./plan-storage.js";

const NONE: ReadonlySet<PlanProductId> = new Set();

/** The storage of a tab belongs to one site, so the subject alone names the member. */
const currentMember = (): string | null => memberOwner(page.data ?? {}).subject || null;

class GuidePlan {
  #held = $state.raw<HeldPlan | null>(null);

  /** A plan that waits for the owner's answer. */
  readonly asked = $derived(
    this.#held && !this.#held.acceptedBy && !this.#isMine() ? this.#held.ids : null
  );
  /**
   * The products of a plan that this member said yes to. A tab can outlive a session, so another
   * member's yes counts for nothing.
   */
  readonly accepted: ReadonlySet<PlanProductId> = $derived(
    this.#held && this.#isMine() ? new Set(this.#held.ids) : NONE
  );

  #isMine(): boolean {
    return this.#held?.acceptedBy === currentMember();
  }

  /** Call it from `onMount`: the server does not know the plan, so the first render has none. */
  restore() {
    let plan = readPlan();
    const member = currentMember();
    if (plan?.acceptedBy === null) {
      // Only the page that heard this yes can tell whose it was. After a load, it is asked again.
      plan =
        this.#held?.acceptedBy === null ? { ids: plan.ids, acceptedBy: member } : { ids: plan.ids };
      writePlan(plan);
    }
    if (member && plan?.acceptedBy && plan.acceptedBy !== member) this.discard();
    else this.#held = plan;
  }

  accept() {
    this.#hold(this.#held && { ids: this.#held.ids, acceptedBy: currentMember() });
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
