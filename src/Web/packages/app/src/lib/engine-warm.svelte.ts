import { onDestroy } from "svelte";
import { getEngineHost, WARM_IDLE_TIMEOUT_MS } from "water-ui";
import { whenIdle } from "#lib/utils/when-idle.js";
import { deferredWatercolour } from "#lib/watercolour-deferral.svelte.js";

/**
 * Warms the watercolour engine from a layout. Artwork created while the engine is cold draws its
 * still (water-ui's `stillUntilReady`). Once the engine is warm, artwork created after it runs
 * live, and a still that its host drives (`seekTo`, `play`) goes live on its painted frame with no
 * visible change. A still that plays its reveal on its own keeps it; `RevealArtwork` is for a
 * page's own artwork, which is its still in the server's HTML and reveals when a client navigation
 * mounts it.
 *
 * The first engine acquire blocks the main thread for a few hundred ms while the wasm loads. Paid
 * on a pointer-enter it freezes the transition that pointer started, and a paint drop's backend is
 * settled within 90 ms of the hover or it falls back to a still. It waits for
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
