<script lang="ts">
  // Mounts the screen with its glucose source in context, as the public clock and the editor's
  // preview provide it.
  import type { ClockFaceConfig } from "#lib/api/index.js";
  import {
    setClockGlucoseSource,
    type ClockGlucoseSource,
  } from "#lib/stores/realtime-store.svelte.js";
  import ClockScreen from "./ClockScreen.svelte";

  interface Props {
    config: ClockFaceConfig;
    glucose: ClockGlucoseSource;
  }

  let { config, glucose }: Props = $props();

  // svelte-ignore state_referenced_locally
  setClockGlucoseSource(glucose);
</script>

<ClockScreen {config} />
