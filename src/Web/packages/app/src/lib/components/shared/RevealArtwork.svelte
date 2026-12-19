<script lang="ts">
  import type { ComponentProps } from "svelte";
  import { prefersReducedMotion } from "svelte/motion";
  import { Artwork, getEngineHost, getPresentation, WARM_IDLE_TIMEOUT_MS } from "water-ui";
  import { watercolourWanted } from "#lib/stores/illustrations.svelte.js";
  import { rendersServerHtml } from "#lib/utils/server-rendered.svelte.js";
  import { whenIdle } from "#lib/utils/when-idle.js";

  /**
   * An `Artwork` for a page's own artwork, which mounts before a layout's delayed warm-up
   * (`warmEngineWhenDue`) and on pages whose layout does not warm the engine.
   *
   * On a server-rendered load it is the `Artwork` itself, on the server and through hydration: the
   * library puts the baked still in the HTML and keeps it, so the picture is on screen with the
   * page and plays no reveal. `priority` has that still's image fetched ahead of the page's
   * scripts. The engine is still warmed at the next idle period, which is what takes a player its
   * host drives (`StepArtwork`) live on that picture, and has the engine up for the pages reached
   * from this one.
   *
   * Mounted on the client after that, it reveals. Under `animated`, a player created while the
   * engine is cold draws its still (the library's `stillUntilReady`) and never plays, so this one
   * holds its slot empty, warms the engine at the next idle period, and mounts once that settles:
   * live where there is a GPU, else its still.
   *
   * It mounts at once, and warms nothing, wherever the player would not run live whatever the
   * engine: the engine already up, watercolour not wanted (`off`, or the browser saving data),
   * `still`, reduced motion, or a `mode` other than `auto`.
   */
  let artworkProps: ComponentProps<typeof Artwork> = $props();

  let settled = $state(rendersServerHtml());

  $effect(() => {
    const engine = getEngineHost();
    const reducedMotion = artworkProps.motion !== "full" && prefersReducedMotion.current;
    const modeChosen = (artworkProps.mode ?? "auto") !== "auto";
    if (
      !watercolourWanted() ||
      getPresentation() !== "animated" ||
      reducedMotion ||
      modeChosen ||
      (engine.ready && !engine.booting)
    ) {
      settled = true;
      return;
    }
    let current = true;
    const cancel = whenIdle(
      () => {
        void engine
          .warm()
          .then(() => engine.whenNotBooting())
          .then(() => {
            if (current) settled = true;
          });
      },
      { timeout: WARM_IDLE_TIMEOUT_MS }
    );
    return () => {
      current = false;
      cancel();
    };
  });
</script>

{#if settled}
  <Artwork priority {...artworkProps} />
{:else}
  <div class={[artworkProps.position ?? "relative", artworkProps.class]} aria-hidden="true"></div>
{/if}
