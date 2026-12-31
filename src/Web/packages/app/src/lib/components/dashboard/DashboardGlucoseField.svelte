<!--
  The field of the current glucose on the dashboard: it sticks as a bar, the line to the chart starts
  at it, and the tours point at it.
-->
<script lang="ts">
  import type { ComponentProps } from "svelte";
  import type { ClassValue } from "svelte/elements";
  import { coachmark } from "@nocturne/coach";
  import { coachFor } from "#lib/coach-marks/copy.svelte.js";
  import type { ChartJoin } from "./chart-join.svelte.js";
  import CurrentGlucoseField from "./CurrentGlucoseField.svelte";
  import StickyGlucoseField from "./StickyGlucoseField.svelte";

  interface Props extends Pick<ComponentProps<typeof CurrentGlucoseField>, "leading"> {
    join: ChartJoin;
    /** Of the place in the page. */
    class?: ClassValue;
  }

  const { join, leading, class: className }: Props = $props();
</script>

<StickyGlucoseField
  {join}
  class={className}
  data-testid="current-glucose-field"
  {@attach join.attachField}
  {@attach coachmark([coachFor("quick-tour.current-bg"), coachFor("share-tour.reading")])}
>
  <CurrentGlucoseField {join} {leading} />
</StickyGlucoseField>
