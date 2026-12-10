import { onDestroy } from "svelte";
import { getEngineHost, WARM_IDLE_TIMEOUT_MS } from "water-ui";
import { whenIdle } from "#lib/utils/when-idle.js";
import { deferredWatercolour } from "#lib/watercolour-deferral.svelte.js";

/**
 * Warms the watercolour engine from a layout, so artwork that mounts after the warm-up draws live:
 * a player chooses still or live once, when it is created, and while the engine is cold it draws
 * its still and keeps it. Artwork mounted before the warm-up keeps its still; see `RevealArtwork`.
 *
 * The first engine acquire blocks the main thread for a few hundred ms while the wasm loads.
 * Paid on a pointer-enter it freezes the transition that pointer started, and a paint drop's
 * backend is settled within 90 ms of the hover or it falls back to a still. It waits for
 * {@link deferredWatercolour} and `ready`, then for idle.
 *
 * The warm-up resolves false where there is no GPU, which needs no handling: that is the case the
 * baked and static paths exist for.
 *
 * Call during component initialisation.
 */
export function warmEngineWhenDue({ ready = () => true }: { ready?: () => boolean } = {}): void {
  const deferral = deferredWatercolour();
  let scheduled = false;
  let cancel: (() => void) | undefined;
  $effect(() => {
    if (scheduled || !deferral.due || !ready()) return;
    scheduled = true;
    cancel = whenIdle(() => void getEngineHost().warm(), { timeout: WARM_IDLE_TIMEOUT_MS });
  });
  onDestroy(() => cancel?.());
}
