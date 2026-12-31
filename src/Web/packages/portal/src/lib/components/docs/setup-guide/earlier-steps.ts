import { SHARED_GUIDE_IDS, installSteps } from "../install/guide-ids.js";
import { product } from "./products.js";

const HOME_ASSISTANT = "homeassistant";
/** The one step that Home Assistant had, before the guide had the steps itself. */
const ONE_STEP = `${HOME_ASSISTANT}/add-connector`;

/** What a step of an older guide is in this one: a finished one has all of its steps finished. */
export function withEarlierSteps(id: string): string[] {
  if (id === ONE_STEP) {
    return product(HOME_ASSISTANT).steps.map((kind) => `${HOME_ASSISTANT}/${kind}`);
  }
  const guide = SHARED_GUIDE_IDS.find((other) => id === `${other}/install-server`);
  if (!guide) return [id];
  const steps = [...installSteps(guide), ...installSteps(guide, true)];
  return steps.filter(({ kind }) => kind !== "get-domain").map(({ kind }) => `${guide}/${kind}`);
}

/** The ids that an older link can have for a step of this guide. */
export const earlierIds = (id: string): readonly string[] =>
  id.startsWith(`${HOME_ASSISTANT}/`) ? [ONE_STEP] : [];
