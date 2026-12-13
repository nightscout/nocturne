<script lang="ts">
  import { untrack } from "svelte";
  import RevealArtwork from "#lib/components/shared/RevealArtwork.svelte";
  import { hostSurface, watchSurface, type ArtworkPlayer } from "water-ui";
  import { artworkMotionReduced } from "#lib/stores/illustrations.svelte.js";
  import { HUB_PAINTING_STOPS } from "#lib/setup-hub/items.svelte.js";

  let {
    stop,
    from,
    onpainted,
    class: className,
  }: {
    /** 0 to {@link HUB_PAINTING_STOPS}; see `hubPaintingStop`. */
    stop: number;
    /** A stop already seen, to paint forward from rather than jump past. */
    from?: number;
    /** Called with the stop once it is on the canvas, or at once when no stop can be shown. */
    onpainted?: (stop: number) => void;
    class?: string;
  } = $props();

  let surface = $state(hostSurface());
  $effect(() => watchSurface((next) => (surface = next)));

  let player = $state.raw<ArtworkPlayer | null>(null);
  function handleReady(ready: ArtworkPlayer) {
    player = ready;
    return () => {
      if (player === ready) player = null;
    };
  }

  // A still is the finished picture whatever the stop, which would claim everything is set up.
  // Under reduced motion the baked strip stands in: it jumps to a stop without animating.
  const mode = $derived(artworkMotionReduced() ? "baked" : "auto");
  const linear = (t: number) => t;

  /** The stop last targeted, which a later stop is painted forward from rather than jumped to. */
  let lastStop: number | undefined = untrack(() => from);
  let seekable = $state(true);
  /**
   * A player that drew the still goes live on that finished picture, so it stays out of sight until
   * the frame at its stop is presented. Kept in the layout (`invisible`, not `hidden`): the player
   * presents no frame on a canvas with no box.
   */
  let shownStill = false;
  let awaitingStop = $state(false);

  /** Handles the next presented frame for the stop being painted towards. */
  let onFrame: ((progress: number, seeking: boolean) => void) | undefined;
  const handleProgress = (progress: number, seeking: boolean) => onFrame?.(progress, seeking);

  $effect(() => {
    const current = player;
    const target = stop;
    if (!current) return;

    const { mode: resolved, motion } = current.state;
    seekable = resolved === "live" || resolved === "baked";
    // Untracked: the host's state written in the callback must not become this effect's input.
    const reached = () => {
      onFrame = undefined;
      awaitingStop = false;
      untrack(() => onpainted?.(target));
    };
    if (!seekable) {
      shownStill = true;
      reached();
      return;
    }
    if (shownStill) {
      shownStill = false;
      awaitingStop = true;
    }

    const previous = lastStop;
    lastStop = target;
    const position = target / HUB_PAINTING_STOPS;

    const settle = () => {
      current.pause();
      current.seekTo(position);
      onFrame = (_, seeking) => {
        if (!seeking) reached();
      };
    };
    if (previous === undefined || previous >= target || motion === "reduced") {
      settle();
    } else {
      current.seekTo(previous / HUB_PAINTING_STOPS);
      current.play();
      // A live play finishes on its last whole tick, at a progress just short of 1.
      onFrame = (progress, seeking) => {
        if (!seeking && (progress >= position || current.state.finished)) settle();
      };
    }
    return () => (onFrame = undefined);
  });
</script>

<RevealArtwork
  artwork="hub-dawn-ridges"
  palette="dusk"
  {surface}
  {mode}
  easing={linear}
  durationMs={9000}
  autoplay="never"
  onready={handleReady}
  onprogress={handleProgress}
  class="{seekable ? '' : 'hidden'} {awaitingStop ? 'invisible' : ''} {className ?? ''}"
/>
