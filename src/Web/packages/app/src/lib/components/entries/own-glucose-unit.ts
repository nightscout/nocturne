import { GlucoseUnit } from "#lib/api/index.js";
import { getGlucoseUnits } from "#lib/stores/appearance-store.svelte.js";

/** The unit a new BG check starts with: the one the person reads glucose in. */
export function ownGlucoseUnit(): GlucoseUnit {
  return getGlucoseUnits() === "mmol" ? GlucoseUnit.Mmol : GlucoseUnit.MgDl;
}
