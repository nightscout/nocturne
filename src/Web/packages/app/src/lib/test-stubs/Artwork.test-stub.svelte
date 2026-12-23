<script lang="ts" module>
  /** Stands in for the `ArtworkPlayer` the real component hands to `onready`. */
  export const fakePlayer = {
    seeks: [] as number[],
    plays: 0,
    state: {
      mode: "live" as "live" | "baked" | "static" | "none",
      motion: "full" as "full" | "reduced",
      progress: 0,
      playing: false,
      finished: false,
    },
    onprogress: undefined as ((progress: number, seeking: boolean) => void) | undefined,
    refire: undefined as (() => void) | undefined,
    /** A still-first player going live: the last ready's cleanup runs, then ready fires again. */
    goLive() {
      fakePlayer.state.mode = "live";
      fakePlayer.state.motion = "full";
      fakePlayer.refire?.();
    },
    seekTo(progress: number) {
      fakePlayer.seeks.push(progress);
      fakePlayer.state.progress = progress;
    },
    /**
     * Presents a frame; one that shows the latest `seekTo` target is presented with `seeking`
     * false.
     */
    present(seeking = false) {
      fakePlayer.onprogress?.(fakePlayer.state.progress, seeking);
    },
    play() {
      fakePlayer.plays += 1;
      fakePlayer.state.playing = true;
    },
    pause() {
      fakePlayer.state.playing = false;
    },
  };
</script>

<script lang="ts">
  import { untrack } from "svelte";

  let {
    onready,
    onprogress,
    autoplay,
    artwork,
    icon,
    surface,
    mode,
    class: className,
  }: {
    onready?: (player: typeof fakePlayer) => void | (() => void);
    onprogress?: (progress: number, seeking: boolean) => void;
    autoplay?: string;
    artwork?: string;
    icon?: { name: string };
    surface?: string;
    mode?: string;
    class?: string;
  } = $props();

  $effect(() =>
    untrack(() => {
      let cleanup = onready?.(fakePlayer);
      fakePlayer.refire = () => {
        cleanup?.();
        cleanup = onready?.(fakePlayer);
      };
      return () => (fakePlayer.refire = undefined);
    })
  );
  $effect(() => {
    fakePlayer.onprogress = onprogress;
    return () => (fakePlayer.onprogress = undefined);
  });
</script>

<div
  data-testid="artwork"
  data-artwork={artwork ?? icon?.name}
  data-autoplay={autoplay}
  data-surface={surface}
  data-mode={mode}
  class={className}
></div>
