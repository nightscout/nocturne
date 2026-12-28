<script lang="ts">
  /** How long a gap in the readings must be to show in a glucose trace that can hide shorter ones. */
  import type { GlucoseTrace } from "#lib/api/index.js";
  import { minutesText } from "#lib/utils/count-phrases.svelte.js";

  interface Props {
    glucose: GlucoseTrace | null;
    /** Which drawing the trace is in. The page can show a note for each, with different lengths. */
    drawing: "strip" | "lane";
  }

  let { glucose, drawing }: Props = $props();

  const length = $derived(
    glucose?.points?.length && glucose.shortestGapMinutes != null
      ? minutesText(glucose.shortestGapMinutes)
      : null
  );
</script>

{#if length !== null}
  <p class="pt-1 text-xs text-muted-foreground">
    {#if drawing === "strip"}
      In this strip, the glucose line breaks at each gap of {length} or more. It can hide shorter
      gaps.
    {:else}
      In the Glucose lane, the glucose line breaks at each gap of {length} or more. It can hide
      shorter gaps.
    {/if}
  </p>
{/if}
