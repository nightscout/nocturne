<script lang="ts">
  import { appChartContext } from "./app-chart-context.svelte";
  import { Chart, Svg } from "layerchart";
  import { scaleTime } from "d3-scale";
  import {
    BasalDeliveryOrigin,
    ChartColor,
    DeviceEventType,
    SystemEventType,
  } from "#lib/api/index.js";
  import MarkCounter from "./MarkCounter.test.svelte";
  import {
    BgCheckMarkers,
    BolusMarker,
    CarbMarker,
    DeviceEventMarker,
    SystemEventMarker,
    TrackerExpirationMarker,
    BasalInjectionMarker,
    BasalTrack,
    SwimLaneTrack,
    TemporaryTargetTrack,
  } from "@nocturne/charts";
  import { partialView, setGlucoseChartContext } from "@nocturne/charts";
  import { computeTrackLayout } from "@nocturne/charts/core";
  import type {
    ChartBasalPoint,
    DisplaySpan,
    DisplayTempBasalSpan,
    DisplayTemporaryTargetSpan,
    MarkerClick,
  } from "@nocturne/charts";

  interface Props {
    counter: { marks: number; components: number };
    /** Datum count per marker kind, and per basal span / swim-lane span / inferred step. */
    n?: number;
    /** Spans of each kind placed after the x domain ends, which no track may draw. */
    offDomain?: number;
    width?: number;
    height?: number;
    onMarkerClick?: MarkerClick;
  }

  let {
    counter,
    n = 60,
    offDomain = 0,
    width = 800,
    height = 400,
    onMarkerClick = () => {},
  }: Props = $props();

  const baseTime = new Date("2026-01-01T00:00:00Z").getTime();
  const stepMs = 5 * 60 * 1000;
  const at = (i: number) => new Date(baseTime + i * stepMs);

  const glucoseYMax = 400;
  const maxBasalRate = 3;

  const indices = $derived(Array.from({ length: n }, (_, i) => i));
  const spanIndices = $derived(Array.from({ length: n + offDomain }, (_, i) => i));

  // Every basal point carries Inferred origin so the whole series lands in the
  // hatched branch — the densest per-datum path in BasalTrack.
  const basalData = $derived(
    indices.map((i): ChartBasalPoint => ({
      timestamp: at(i).getTime(),
      rate: 0.5 + (i % 4) * 0.25,
      scheduledRate: undefined,
      extendedBolusRate: undefined,
      countedByBolus: undefined,
      origin: BasalDeliveryOrigin.Inferred,
      fillColor: ChartColor.InsulinTempBasal,
      strokeColor: ChartColor.InsulinTempBasal,
    }))
  );

  const tempBasalSpans = $derived(
    spanIndices.map((i): DisplayTempBasalSpan => ({
      id: `span-${i}`,
      startTime: at(i),
      endTime: at(i + 1),
      displayStart: at(i),
      displayEnd: at(i + 1),
      color: "var(--color-insulin-basal)",
      rate: i % 2 === 0 ? 0.75 : null,
      percent: i % 2 === 0 ? null : 120,
    }))
  );

  const staleBasalData = $derived({ start: at(0), end: at(n) });

  function laneSpans(lane: string): DisplaySpan[] {
    return spanIndices.map((i) => ({
      id: `${lane}-${i}`,
      state: `${lane} ${i}`,
      startTime: at(i),
      endTime: at(i + 1),
      displayStart: at(i),
      displayEnd: at(i + 1),
      color: `var(--lane-${lane})`,
    }));
  }

  const pumpModeSpans = $derived(laneSpans("pump-mode"));
  const overrideSpans = $derived(laneSpans("override"));
  const profileSpans = $derived(laneSpans("profile"));
  const activitySpans = $derived(laneSpans("activity"));
  const temporaryTargetSpans = $derived(
    spanIndices.map((i): DisplayTemporaryTargetSpan => ({
      id: `temporary-target-${i}`,
      startTime: at(i),
      endTime: at(i + 1),
      displayStart: at(i),
      displayEnd: at(i + 1),
      low: 90 + (i % 3) * 10,
      high: 110,
      reason: null,
    }))
  );

  // Minimal ChartDataView stub: BasalTrack, SwimLaneTrack and TemporaryTargetTrack read only these fields.
  const engineStub = partialView({
    get basalData() {
      return basalData;
    },
    get scheduledBasalData() {
      return [];
    },
    get basalGaps() {
      return [];
    },
    get basalUntil() {
      return at(spanIndices.length).getTime();
    },
    get displayTempBasalSpans() {
      return tempBasalSpans;
    },
    get staleBasalData() {
      return staleBasalData;
    },
    get displayPumpModeSpans() {
      return pumpModeSpans;
    },
    get displayOverrideSpans() {
      return overrideSpans;
    },
    get displayProfileSpans() {
      return profileSpans;
    },
    get displayActivitySpans() {
      return activitySpans;
    },
    get displayTemporaryTargetSpans() {
      return temporaryTargetSpans;
    },
    get bgCheckMarkers() {
      return indices.map((i) => ({ time: at(i), glucose: 120, recordId: `check-${i}` }));
    },
    thresholds: null,
    maxBasalRate,
  });

  const layout = $derived(
    computeTrackLayout(
      height,
      glucoseYMax,
      maxBasalRate,
      1,
      { basal: true, iob: false, cob: false },
      { pumpMode: true, override: true, profile: true, activity: true },
      0
    )
  );

  const ctx = appChartContext({
    get view() {
      return engineStub;
    },
    get layout() {
      return layout;
    },
  });
  setGlucoseChartContext(ctx);

  const xDomain = $derived<[Date, Date]>([at(0), at(n)]);
</script>

<div
  class="h-(--harness-h) w-(--harness-w)"
  style:--harness-w="{width}px"
  style:--harness-h="{height}px"
  data-testid="harness-root"
>
  <Chart
    data={basalData}
    x={(d: ChartBasalPoint) => new Date(d.timestamp ?? 0)}
    y={(d: ChartBasalPoint) => d.rate ?? 0}
    xScale={scaleTime()}
    {xDomain}
    yDomain={[0, glucoseYMax]}
    padding={{ left: 0, right: 0, top: 0, bottom: 0 }}
  >
    <Svg>
      <MarkCounter {counter} />
      <BasalTrack />
      <SwimLaneTrack />
      <TemporaryTargetTrack />
      <BgCheckMarkers {onMarkerClick} />
      {#each indices as i (i)}
        <BolusMarker
          time={new Date(i * 60_000)}
          xPos={i * 10}
          yPos={100}
          insulin={1.5}
          isOverride={i % 3 === 0}
          recordId="bolus-{i}"
          {onMarkerClick}
        />
        <CarbMarker
          time={new Date(i * 60_000)}
          xPos={i * 10}
          yPos={150}
          carbs={30}
          label={i % 2 === 0 ? "Lunch" : null}
          recordId="carb-{i}"
          {onMarkerClick}
        />
        <DeviceEventMarker
          time={new Date(i * 60_000)}
          xPos={i * 10}
          yPos={200}
          eventType={DeviceEventType.SiteChange}
          color="var(--color-muted-foreground)"
          recordId="event-{i}"
          {onMarkerClick}
        />
        <SystemEventMarker
          xPos={i * 10}
          yPos={250}
          eventType={SystemEventType.Alarm}
          color="var(--color-muted-foreground)"
        />
        <TrackerExpirationMarker
          xPos={i * 10}
          lineTop={0}
          lineBottom={height}
          basalTrackTop={0}
          time={at(i)}
          color="var(--color-muted-foreground)"
        />
        <BasalInjectionMarker
          xPos={i * 10}
          lineTop={0}
          lineBottom={height}
          units={12}
          insulinName="Lantus"
        />
      {/each}
    </Svg>
  </Chart>
</div>
