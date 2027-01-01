<script lang="ts">
  /**
   * Calendar-day cell that fills the cell with a mini CGM curve via {@link GlucoseSparkline}. Falls
   * back to a "No data" label when `entries` is empty.
   */
  import GlucoseSparkline from "./GlucoseSparkline.svelte";
  import type { SparklineEntry } from "#lib/components/calendar/sparkline-entry.js";
  import ChartSummary from "#lib/components/charts/ChartSummary.svelte";

  interface Props {
    /** Glucose entries for the day */
    entries: SparklineEntry[];
    /** The calendar day in Unix milliseconds: its start and its exclusive end */
    day?: { startMills: number; endMills: number };
    /** The day as text, which names the report the button opens. */
    date: string;
    /** The glucose ceiling the cells of one view share, as {@link GlucoseSparkline}'s `ceiling`. */
    ceiling?: number | null;
    /** Opens the day's report. Without it the cell is no button. */
    onclick?: () => void;
  }

  let { entries, day, date, ceiling, onclick }: Props = $props();
</script>

{#snippet curve()}
  {#if entries.length > 0}
    <GlucoseSparkline {entries} {day} {ceiling} />
  {:else}
    <svg width="100%" height="100%" class="rounded-lg overflow-hidden">
      <text
        x="50%"
        y="50%"
        text-anchor="middle"
        dominant-baseline="middle"
        class="fill-muted-foreground text-3xs"
      >
        No data
      </text>
    </svg>
  {/if}
{/snippet}

{#if onclick}
  <!-- eslint-disable-next-line no-restricted-syntax -- the whole chart is the click target -->
  <button
    type="button"
    class="absolute inset-0 cursor-pointer focus:outline-hidden focus:-outline-offset-2 focus:ring-2 focus:ring-primary focus:ring-inset rounded-lg"
    {onclick}
  >
    <ChartSummary text={`Open the report for ${date}.`} />
    {@render curve()}
  </button>
{:else}
  <div class="absolute inset-0">{@render curve()}</div>
{/if}
