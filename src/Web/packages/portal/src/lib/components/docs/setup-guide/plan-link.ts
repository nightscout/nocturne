import {
  PLAN_IDS_WITHOUT_STEP,
  planFragment,
  type PlanProductId,
} from "@nocturne/app/constants/setup-plan";
import type { Plan } from "./plan.js";

/**
 * The products of the plan for the setup of Nocturne, each once. It leaves out what another one
 * covers, and is empty when the setup has no step for any of them. A site that is there does not
 * ask for Nightscout: the guide has the steps of the move.
 */
export function planProducts({ chapters }: Plan, siteReady: boolean): PlanProductId[] {
  const ids = chapters.flatMap(({ steps }) => steps.flatMap(({ product: id }) => id ?? []));
  const hasStep = (id: PlanProductId) =>
    !PLAN_IDS_WITHOUT_STEP.has(id) && !(siteReady && id === "nightscout");
  return ids.some(hasStep) ? [...new Set(ids)] : [];
}

/**
 * The end of the link that opens the setup of Nocturne with the plan. It is only for the button to
 * the person's own site: not for a code, another link or an event.
 */
export const linkedPlan = (ids: readonly PlanProductId[]) =>
  ids.length > 0 ? planFragment(ids) : "";
