<script lang="ts" module>
  import type { ArtworkId, IconArtworkSource, PaletteId } from "water-ui";
  import { databaseArtwork, fingerprintArtwork } from "#lib/watercolour-icons.js";

  type StepArtSource =
    | { artwork: ArtworkId; icon?: undefined; palette: PaletteId }
    | { icon: IconArtworkSource; artwork?: undefined; palette: PaletteId };

  export const STEP_ART = {
    welcome: { artwork: "crescent-moon", palette: "moonlight" },
    account: { icon: fingerprintArtwork, palette: "water" },
    who: { artwork: "people-group", palette: "dusk" },
    units: { artwork: "world-globe", palette: "water" },
    source: { artwork: "plug", palette: "slate" },
    import: { icon: databaseArtwork, palette: "slate" },
    done: { artwork: "confirmation-mark", palette: "moss" },
  } as const satisfies Record<string, StepArtSource>;

  export type StepArt = keyof typeof STEP_ART;
</script>

<script lang="ts">
  import RevealArtwork from "#lib/components/shared/RevealArtwork.svelte";
  import { rendersServerHtml } from "#lib/utils/server-rendered.svelte.js";
  import { hostSurface, watchSurface, type ArtworkPlayer, type Surface } from "water-ui";

  let {
    art,
    progress,
    class: className,
  }: {
    art: StepArt;
    /** 0..1. When set, the reveal follows it instead of playing on its own. */
    progress?: number;
    class?: string;
  } = $props();

  const source: StepArtSource = $derived(STEP_ART[art]);

  // Left unset, Artwork reads the host surface once; passed, a theme change rebuilds its player.
  // It starts unset on a server-rendered load: the server cannot see the theme, so it paints the
  // still for both surfaces and CSS shows the host's.
  let surface = $state<Surface | undefined>(rendersServerHtml() ? undefined : hostSurface());
  $effect(() => watchSurface((next) => (surface = next)));

  let player = $state<ArtworkPlayer | null>(null);
  function handleReady(ready: ArtworkPlayer) {
    player = ready;
    return () => {
      if (player === ready) player = null;
    };
  }

  const autoplay = $derived(progress === undefined ? "once" : "never");

  $effect(() => {
    if (!player || progress === undefined) return;
    if (player.state.motion === "reduced") return;
    player.seekTo(progress);
  });
</script>

<RevealArtwork
  artwork={source.artwork}
  icon={source.icon}
  palette={source.palette}
  {surface}
  motion="auto"
  {autoplay}
  onready={handleReady}
  class={className}
/>
