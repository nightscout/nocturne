<script lang="ts" module>
  import type { Snippet } from "svelte";

  /**
   * The editor's controls around a face, so the editor draws the face through the renderer the
   * screen uses. Each snippet takes the content it wraps.
   */
  export interface ClockFaceEditor {
    row: Snippet<[rowIndex: number, content: Snippet]>;
    element: Snippet<[rowIndex: number, elementIndex: number, content: Snippet]>;
    /** Over the background chart, which has no place in a row to select it by. */
    backgroundChart: Snippet<[rowIndex: number, elementIndex: number]>;
    above: Snippet;
    below: Snippet;
  }
</script>

<script lang="ts">
  import { browser } from "$app/env";
  import { shortElementName } from "#lib/clock-builder/labels.svelte.js";
  import { Now } from "#lib/hooks/now.svelte.js";
  import { getClockGlucoseSource } from "#lib/stores/realtime-store.svelte.js";
  import {
    backgroundImageUrl,
    buildCustomCssString,
    buildStyleString,
    clockBackgroundStyle,
    elementInfo,
    elementSize,
    getElementColor,
    isFilledByGlucose,
    getFontClass,
    getFontWeightClass,
    isBackgroundChart,
  } from "#lib/clock-builder/index.js";
  import { faceUnits, renderClockElementValue } from "#lib/components/clock/element-value.js";
  import TrendArrow from "@nocturne/ui/ui/trend-arrow.svelte";
  import { shownDirection } from "@nocturne/ui/glucose";
  import ClockChart from "#lib/components/clock/ClockChart.svelte";
  import ClockTrackers from "#lib/components/clock/ClockTrackers.svelte";
  import {
    clockDefaultsOf,
    getClockFaceDataSource,
    visibleTrackers,
  } from "#lib/components/clock/clock-face-data.svelte.js";
  import { getChartOptions } from "#lib/api/generated/metadatas.generated.remote.js";
  import type { ClockElement, ClockFaceConfig } from "#lib/api/index.js";
  import {
    advance,
    angleToVel,
    computeAngleToCorner,
    randomNonAxialAngle,
    type Vec2,
  } from "#lib/components/clock/screensaver-math.js";
  import ScreensaverPulse from "#lib/components/clock/ScreensaverPulse.svelte";
  import { isClockReadingStale } from "#lib/components/clock/staleness.js";
  import { serverTime } from "#lib/stores/server-clock.svelte.js";
  import { summaryReads } from "#lib/stores/current-glucose-status.svelte.js";
  import { glucoseReadingText } from "#lib/utils/glucose-reading-text.svelte.js";

  interface Props {
    config: ClockFaceConfig;
    /** Scale factor for compact previews (default 1 = full size) */
    scale?: number;
    /** Whether to show charts (disable for small previews) */
    showCharts?: boolean;
    /** Additional CSS class for the container */
    class?: string;
    /** Enable bouncing screensaver mode. Only honour from fullscreen views. */
    screensaver?: boolean;
    /** Speak the reading politely when it changes. Only the screen a person watches does. */
    announce?: boolean;
    /** Set in the editor, where an element that shows nothing is named so it can be selected. */
    editor?: ClockFaceEditor;
  }

  let {
    config,
    scale = 1,
    showCharts = true,
    class: className = "",
    screensaver = false,
    announce = false,
    editor,
  }: Props = $props();

  // Live glucose source: the realtime store in authenticated previews, or the
  // polling PublicClockStore on an anonymous public clock link.
  const glucose = getClockGlucoseSource(summaryReads);
  // Everything else the elements show: IOB, COB, basal, forecast, time in range, trackers, charts.
  const faceData = getClockFaceDataSource();
  // What an element draws for a setting it does not name; none until the API has served them.
  const chartOptions = getChartOptions();
  const defaults = $derived(clockDefaultsOf(chartOptions.current));

  const currentBG = $derived(glucose.currentBG);
  const direction = $derived(glucose.direction);
  const arrowDirection = $derived(shownDirection(direction, glucose.outsideSensorRange));
  const lastUpdated = $derived(glucose.lastUpdated);

  const clock = new Now(1000);
  const currentTime = $derived(new Date(clock.current));

  const isStale = $derived(
    isClockReadingStale(config?.settings?.staleMinutes, lastUpdated, serverTime(clock.current))
  );

  // A stale reading has no range, so neither its colours nor its text claim one.
  const faceStatus = $derived(isStale ? undefined : glucose.status);

  const readingText = $derived(
    glucoseReadingText(
      {
        value: currentBG,
        outsideSensorRange: glucose.outsideSensorRange,
        direction,
        status: faceStatus,
      },
      faceUnits(config?.settings),
      !isStale
    )
  );

  const backgroundChart = $derived.by(() => {
    const rows = config?.rows ?? [];
    for (let rowIndex = 0; rowIndex < rows.length; rowIndex++) {
      const elements = rows[rowIndex].elements ?? [];
      const elementIndex = elements.findIndex(isBackgroundChart);
      if (elementIndex >= 0) return { rowIndex, elementIndex, element: elements[elementIndex] };
    }
    return null;
  });

  const filled = $derived(isFilledByGlucose(config?.settings, faceStatus));
  const bgStyle = $derived(clockBackgroundStyle(config?.settings, faceStatus, "var(--background)"));

  const hasImage = $derived(backgroundImageUrl(config?.settings) !== undefined);
  const overlayOpacity = $derived(
    hasImage ? (100 - (config.settings?.backgroundOpacity ?? 100)) / 100 : 0
  );

  // Screensaver bouncing state
  const SCREENSAVER_SPEED = 60; // px/sec
  const CORNER_HIT_MIN_MS = 10 * 60 * 1000;
  const CORNER_HIT_MAX_MS = 20 * 60 * 1000;
  const CORNER_ARM_LEAD_MS = 30 * 1000;

  let bouncerRef: HTMLDivElement | null = $state(null);
  let blockSize = $state({ w: 0, h: 0 });
  let viewportSize = $state({ w: 0, h: 0 });
  let pos = $state<Vec2>({ x: 0, y: 0 });
  let vel = $state<Vec2>({ x: 0, y: 0 });
  let pulses = $state<{ id: number; x: number; y: number }[]>([]);
  let pulseSeq = 0;

  let nextCornerHitAt = 0;
  let armedForCorner = false;

  function scheduleNextCornerHit() {
    const span = CORNER_HIT_MAX_MS - CORNER_HIT_MIN_MS;
    nextCornerHitAt = Date.now() + CORNER_HIT_MIN_MS + Math.random() * span;
    armedForCorner = false;
  }

  function emitPulse(x: number, y: number) {
    const id = ++pulseSeq;
    pulses = [...pulses, { id, x, y }];
  }

  function removePulse(id: number) {
    pulses = pulses.filter((p) => p.id !== id);
  }

  function pickCorner(): Vec2 {
    const maxX = Math.max(0, viewportSize.w - blockSize.w);
    const maxY = Math.max(0, viewportSize.h - blockSize.h);
    const corners: Vec2[] = [
      { x: 0, y: 0 },
      { x: maxX, y: 0 },
      { x: 0, y: maxY },
      { x: maxX, y: maxY },
    ];
    return corners[Math.floor(Math.random() * corners.length)];
  }

  $effect(() => {
    if (!browser || !screensaver || !bouncerRef) return;
    const ro = new ResizeObserver((entries) => {
      const e = entries[0];
      if (!e) return;
      blockSize = { w: e.contentRect.width, h: e.contentRect.height };
    });
    ro.observe(bouncerRef);
    return () => ro.disconnect();
  });

  $effect(() => {
    if (!browser || !screensaver) return;

    const updateViewport = () => {
      viewportSize = { w: window.innerWidth, h: window.innerHeight };
    };
    updateViewport();
    window.addEventListener("resize", updateViewport);

    const angle = randomNonAxialAngle(Math.random);
    vel = angleToVel(angle, SCREENSAVER_SPEED);
    scheduleNextCornerHit();

    let raf = 0;
    let lastT = 0;
    let positioned = false;

    const tick = (t: number) => {
      if (document.visibilityState !== "visible") {
        lastT = 0;
        raf = requestAnimationFrame(tick);
        return;
      }
      if (blockSize.w <= 0 || blockSize.h <= 0) {
        lastT = 0;
        raf = requestAnimationFrame(tick);
        return;
      }
      if (!positioned) {
        pos = {
          x: Math.random() * Math.max(0, viewportSize.w - blockSize.w),
          y: Math.random() * Math.max(0, viewportSize.h - blockSize.h),
        };
        positioned = true;
      }
      if (lastT === 0) lastT = t;
      const dt = Math.min(0.05, (t - lastT) / 1000);
      lastT = t;

      const now = Date.now();
      if (!armedForCorner && now >= nextCornerHitAt - CORNER_ARM_LEAD_MS) {
        armedForCorner = true;
      }

      const result = advance(
        pos,
        vel,
        {
          blockW: blockSize.w,
          blockH: blockSize.h,
          viewportW: viewportSize.w,
          viewportH: viewportSize.h,
        },
        dt
      );

      pos = result.pos;
      vel = result.vel;

      const hitX = result.hitLeft || result.hitRight;
      const hitY = result.hitTop || result.hitBottom;

      if (armedForCorner && (hitX || hitY) && !(hitX && hitY)) {
        // Just bounced off one wall. Steer the new trajectory to a corner
        // from the post-bounce position so the direction change is hidden
        // inside the bounce.
        const target = pickCorner();
        vel = computeAngleToCorner(pos, target, SCREENSAVER_SPEED);
      }

      if (hitX && hitY) {
        const cx = result.hitLeft ? 0 : viewportSize.w;
        const cy = result.hitTop ? 0 : viewportSize.h;
        emitPulse(cx, cy);
        if (armedForCorner) scheduleNextCornerHit();
      }

      raf = requestAnimationFrame(tick);
    };
    raf = requestAnimationFrame(tick);

    return () => {
      cancelAnimationFrame(raf);
      window.removeEventListener("resize", updateViewport);
      pulses = [];
    };
  });
</script>

{#snippet placeholder(element: ClockElement)}
  {@const info = elementInfo(element.type)}
  <span
    class="leading-none italic"
    style={buildStyleString(element, faceStatus, scale, filled, true)}
  >
    {info ? shortElementName(info.type) : element.type}
  </span>
{/snippet}

{#snippet elementBody(element: ClockElement)}
  {#if element.type === "chart"}
    <div
      class="overflow-hidden rounded {showCharts ? '' : 'border border-current/10'}"
      style="width: {(element.width || 400) * scale}px; height: {(element.height || 200) *
      scale}px;"
    >
      {#if showCharts && defaults}
        <ClockChart
          chartConfig={element.chartConfig}
          hours={element.hours}
          glucoseUnits={faceUnits(config?.settings)}
          {defaults}
        />
      {/if}
    </div>
  {:else if isStale && (element.type === "arrow" || element.type === "delta")}
    <!-- A trend describes the reading as it was, so an old one has none. -->
    {#if editor}
      {@render placeholder(element)}
    {/if}
  {:else if element.type === "arrow"}
    {@const size = elementSize(element) * scale}
    {@const customCss = buildCustomCssString(element)}
    <div
      class="flex items-center"
      style="color: {getElementColor(element, faceStatus, filled)}; opacity: {element.style
        ?.opacity ?? 1.0};{customCss ? ` ${customCss}` : ''}"
    >
      {#if arrowDirection !== null}
        <TrendArrow direction={arrowDirection} {size} />
      {/if}
    </div>
  {:else if element.type === "tracker" || element.type === "trackers"}
    {@const trackers = visibleTrackers(element, faceData.data, clock.current)}
    {@const customCss = buildCustomCssString(element)}
    {#if editor && trackers.length === 0}
      {@render placeholder(element)}
    {:else}
      <ClockTrackers
        {trackers}
        show={element.show}
        size={elementSize(element) * scale}
        class="{getFontClass(element.style?.font)} {getFontWeightClass(element.style?.fontWeight)}"
        style="color: {getElementColor(element, faceStatus, filled)}; opacity: {element.style
          ?.opacity ?? 1.0};{customCss ? ` ${customCss}` : ''}"
      />
    {/if}
  {:else}
    {@const value = renderClockElementValue(
      element,
      config.settings,
      glucose,
      currentTime,
      faceData.data,
      defaults
    )}
    {#if editor && !value}
      {@render placeholder(element)}
    {:else}
      <span
        class="leading-none tabular-nums {getFontClass(element.style?.font)} {getFontWeightClass(
          element.style?.fontWeight
        )} {isStale && element.type === 'sg' ? 'line-through' : ''}"
        style={buildStyleString(
          element,
          faceStatus,
          scale,
          filled,
          isStale && element.type === "sg"
        )}
      >
        {value}
      </span>
    {/if}
  {/if}
{/snippet}

{#snippet body()}
  {#if announce}
    <span role="status" aria-live="polite" aria-atomic="true" class="sr-only">
      {readingText.announcement}
    </span>
  {/if}
  <!-- Background overlay for image opacity -->
  {#if hasImage}
    <div class="absolute inset-0 bg-black" style="opacity: {overlayOpacity}"></div>
  {/if}

  {#if backgroundChart}
    <div class="absolute inset-0 z-0">
      {#if showCharts && defaults}
        <ClockChart
          chartConfig={backgroundChart.element.chartConfig}
          hours={backgroundChart.element.hours}
          glucoseUnits={faceUnits(config?.settings)}
          {defaults}
        />
      {/if}
    </div>
    {#if editor}
      <div class="absolute left-2 top-2 z-20">
        {@render editor.backgroundChart(backgroundChart.rowIndex, backgroundChart.elementIndex)}
      </div>
    {/if}
  {/if}

  <div
    data-testid="clock-face-rows"
    class="relative z-10 flex flex-col items-center p-2"
    style="gap: min({12 * scale}px, 2vmin);"
  >
    {@render editor?.above()}
    {#each config?.rows ?? [] as row, rowIndex (rowIndex)}
      {#snippet rowContent()}
        <div class="flex items-center" style="gap: min({8 * scale}px, 2vmin);">
          {#each row.elements ?? [] as element, elementIndex (elementIndex)}
            {#if !isBackgroundChart(element)}
              {#snippet content()}
                {@render elementBody(element)}
              {/snippet}
              {#if editor}
                {@render editor.element(rowIndex, elementIndex, content)}
              {:else}
                {@render content()}
              {/if}
            {/if}
          {/each}
        </div>
      {/snippet}
      {#if editor}
        {@render editor.row(rowIndex, rowContent)}
      {:else}
        {@render rowContent()}
      {/if}
    {/each}
    {@render editor?.below()}
  </div>
{/snippet}

<!-- `dark`: a clock is a dark screen whatever theme the app is in. -->
{#if screensaver}
  <div class="{className} dark fixed inset-0 overflow-hidden bg-black text-foreground">
    <div
      bind:this={bouncerRef}
      class="absolute"
      style="transform: translate3d({pos.x}px, {pos.y}px, 0); will-change: transform;"
    >
      <div
        class="relative flex flex-col items-center justify-center overflow-hidden"
        style={bgStyle}
      >
        {@render body()}
      </div>
    </div>
    {#each pulses as p (p.id)}
      <ScreensaverPulse x={p.x} y={p.y} ondone={() => removePulse(p.id)} />
    {/each}
  </div>
{:else}
  <!-- In the editor the face grows to its widest row and leaves the scrolling to the canvas, so a
       row wider than the canvas is scrolled to rather than clipped at both edges. -->
  <div
    class="{className} dark relative flex flex-col items-center justify-center text-foreground {editor
      ? 'min-h-full w-max min-w-full'
      : 'overflow-hidden'}"
    style={bgStyle}
  >
    {@render body()}
  </div>
{/if}
