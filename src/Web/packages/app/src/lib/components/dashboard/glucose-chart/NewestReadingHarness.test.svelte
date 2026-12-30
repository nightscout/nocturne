<script lang="ts">
  // The real chart card in a page the width of the viewport, with the position it reports.
  import type { ComponentProps } from "svelte";
  import { transformChartData, type TransformedChartData } from "@nocturne/charts/core";
  import { createTestRealtimeStore } from "#lib/test-stubs/test-realtime-store.js";
  import type { RealtimeStore } from "#lib/stores/realtime-store.svelte.js";
  import GlucoseChartCard from "./GlucoseChartCard.svelte";

  type CardProps = ComponentProps<typeof GlucoseChartCard>;

  interface Props {
    readings: { time: number; sgv: number; outsideSensorRange?: string }[];
    card?: Partial<CardProps>;
    hidden?: boolean;
    boxWidth?: string;
    /** Leave the report out, for a card nothing listens to. */
    silent?: boolean;
    onreport?: CardProps["onNewestReading"];
    onstore?: (store: RealtimeStore) => void;
  }

  let {
    readings,
    card = {},
    hidden = false,
    boxWidth = "100%",
    silent = false,
    onreport,
    onstore,
  }: Props = $props();

  const store = createTestRealtimeStore();
  // svelte-ignore state_referenced_locally
  onstore?.(store);

  const chartData = $derived<TransformedChartData & { readAt: number }>({
    readAt: 0,
    ...transformChartData({
      maxBasalRate: 1,
      maxIob: 0,
      minIob: 0,
      maxCob: 0,
      glucoseData: readings,
      basalSeries: [{ timestamp: Date.now() - 48 * 60 * 60 * 1000, rate: 1, scheduledRate: 1 }],
    }),
  });
</script>

<main class="@container/main">
  <div {hidden} class="w-(--box-width)" style:--box-width={boxWidth} data-testid="card-box">
    <GlucoseChartCard
      initialChartData={chartData}
      showPredictions={false}
      onNewestReading={silent ? undefined : onreport}
      {...card}
    />
  </div>
</main>
