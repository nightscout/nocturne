<script lang="ts">
  import type { Snippet } from "svelte";
  import { fade } from "svelte/transition";
  import { artworkMotionReduced } from "#lib/stores/illustrations.svelte.js";
  import { deferredArtwork } from "#lib/watercolour-deferral.svelte.js";
  import FirstReadingEmptyStateLoader from "./FirstReadingEmptyStateLoader.svelte";

  interface Props {
    /**
     * The real glucose chart. This component owns the only instance of it. The boolean argument is
     * whether the chart is known to stay: data is on hand, or the first-reading check found a
     * reading. The caller gates the chart's coach mark on it. While the check loads the chart is up
     * but may yet be replaced by the empty state, and a tip raised on it then would be withdrawn
     * under the reader.
     */
    chart: Snippet<[boolean]>;
    /**
     * Whether the instance already has data on hand (server-loaded glucose or a realtime
     * value/history), or the viewer may not read glucose, so that finding none says nothing about
     * the instance. When true the chart shows and the empty-state check is skipped entirely, so a
     * populated dashboard fires no status query.
     */
    bypass: boolean;
    /** Whether the first-reading check found a reading. Bound out only. */
    chartConfirmed?: boolean;
    /** Whether the empty state stands in for the chart. Bound out only. */
    chartHidden?: boolean;
    /** Passed through to the empty-state loader; see its docs. */
    recentHistoryReady: boolean;
    /** Passed through to the empty-state loader; see its docs. */
    hasRecentHistory: boolean;
  }

  let {
    chart,
    bypass,
    chartConfirmed = $bindable(false),
    chartHidden = $bindable(false),
    recentHistoryReady,
    hasRecentHistory,
  }: Props = $props();

  /** Short enough that the chart is readable within a second of the reading. */
  const ARRIVAL_FADE_MS = 700;

  let emptyStateShown = $state(false);

  // The chart is rendered once, here, so it is never destroyed and remounted as
  // the empty state comes and goes; it is only hidden behind the empty state.
  const hidden = $derived(!bypass && emptyStateShown);
  $effect.pre(() => {
    chartHidden = hidden;
  });
  const chartStays = $derived(bypass || chartConfirmed);

  // Data turning up while the empty state is on screen is the tenant's first
  // reading ever: the empty state only shows when none has arrived, and the
  // loader unmounts with `bypass`, so nothing resets `emptyStateShown`.
  const firstReadingArrived = $derived(bypass && emptyStateShown);
  // The sunrise mounts as the reading lands and is released straight away, so
  // all it plays is its fade off the chart already in place beneath it.
  let arrivalShown = $state(true);
  // Loaded while the empty state shows, so it is in hand when the reading lands; a reading that
  // lands before deferred watercolour comes due plays no sunrise.
  const arrivalArtwork = deferredArtwork(
    () => import("#lib/watercolour/artwork.js"),
    () => emptyStateShown
  );
  $effect(() => {
    if (firstReadingArrived) arrivalShown = false;
  });
</script>

<div class="relative" {hidden} aria-hidden={hidden}>
  {@render chart(chartStays)}

  {#if firstReadingArrived && arrivalShown && arrivalArtwork.component && !artworkMotionReduced()}
    <div
      data-testid="first-reading-arrival"
      aria-hidden="true"
      class="pointer-events-none absolute inset-0 grid place-items-center rounded-xl border bg-card"
      out:fade={{ duration: ARRIVAL_FADE_MS }}
    >
      <arrivalArtwork.component
        artwork="sunrise"
        palette="ember"
        motion="reduced"
        class="size-full max-h-80 max-w-80"
      />
    </div>
  {/if}
</div>

<!--
  The loader owns the connector-status query, so keeping it unmounted while the
  instance already has data is what spares a populated dashboard that query.
-->
{#if !bypass}
  <FirstReadingEmptyStateLoader
    {recentHistoryReady}
    {hasRecentHistory}
    onResolve={(show) => (emptyStateShown = show)}
    onChartConfirmed={(confirmed) => (chartConfirmed = confirmed)}
  />
{/if}
