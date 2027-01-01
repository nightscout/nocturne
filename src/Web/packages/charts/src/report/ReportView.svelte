<!--
  A report result as a stack of panels: the report's title and warnings, then each panel by its kind
  (a chart of tracks of layers, figures, a table or two periods) and the summary the API wrote for it. Every word is the API's or the host's (`labels`);
  the title, panel titles, warnings and summaries are written as text. Host controls go in
  `controls`, under each panel's drawing. Consecutive panels of one `group` are one chart's small
  multiples: a grid of small charts (two columns from a medium width) whose tracks share a value
  scale wherever the unit is the same.
-->
<script lang="ts">
  import { LineColorMode } from "../enums.js";
  import type { Snippet } from "svelte";
  import type { ChartFormat } from "../format.js";
  import ComparisonChart from "./ComparisonChart.svelte";
  import DataTable from "./DataTable.svelte";
  import LayeredChart from "./LayeredChart.svelte";
  import {
    panelRuns,
    sharedValueExtents,
    type ChartHorizon,
    type LayerColors,
    type SharedSides,
  } from "./layered/layered-layout.js";
  import StatTiles from "./StatTiles.svelte";
  import ChevronRight from "@lucide/svelte/icons/chevron-right";
  import TriangleAlert from "@lucide/svelte/icons/triangle-alert";
  import type { ReportViewLabels } from "./report-view-labels.js";
  import {
    formatReportFact,
    type ComparisonFigureText,
    type ReportPanel,
    type ReportResult,
    type ReportRow,
  } from "./types.js";

  interface Props {
    report: ReportResult;
    /** Locale and hour cycle; the time zone comes from the report. */
    format: Omit<ChartFormat, "timeZone">;
    labels: ReportViewLabels;
    /** Inline panels have a fixed height; fullscreen panels share the height they are given. */
    displayMode?: "inline" | "fullscreen";
    /** The level of the report's heading; panel headings are one below. */
    headingLevel?: 1 | 2 | 3;
    /** Called when the reader picks a table row; rows are not selectable without it. */
    onselectrow?: (panel: ReportPanel, row: ReportRow, index: number) => void;
    /** Which panels' rows can be picked; every table's when absent. */
    selectable?: (panel: ReportPanel) => boolean;
    /** The picked row. */
    selected?: { panel: string; row: number } | null;
    /** The host's controls for a panel, drawn under its chart, figures or table. */
    controls?: Snippet<[ReportPanel]>;
    /** Draw each chart's key of its layers; a host that names the layers itself leaves it out. */
    legend?: boolean;
    /** Draw each panel's figures; a host that shows them itself leaves them out. */
    facts?: boolean;
    /**
     * The host's words for a panel's heading, in place of the panel's title: a host that names the
     * panels in its own language, such as the groups of small multiples.
     */
    heading?: Snippet<[ReportPanel]>;
    /** Draw each chart in the server's render too. */
    ssr?: boolean;
    /** Time after the report's range that each chart along time shows. */
    horizon?: ChartHorizon;
    /** The colour the host draws a layer of a chart in, by the layer's id, in place of the API's. */
    layerColors?: LayerColors;
    /**
     * Drawn inside a host's own page, which names and explains it: the drawings, figures and
     * warnings only, without the report's title, the panels' headings and context, or the API's
     * sentences and summaries.
     */
    embedded?: boolean;
    /**
     * The host's words for a comparison figure's values and change, where it writes them in its
     * viewer's terms.
     */
    comparisonFigureText?: ComparisonFigureText;
  }

  let {
    report,
    format,
    labels,
    displayMode = "inline",
    headingLevel = 1,
    onselectrow,
    selectable,
    selected = null,
    controls,
    legend = true,
    facts: showFacts = true,
    heading,
    ssr = false,
    horizon,
    layerColors,
    embedded = false,
    comparisonFigureText,
  }: Props = $props();

  /**
   * The report's zone when this browser knows it, so times match the summaries; else the browser's
   * own.
   */
  function knownZone(zone: string): string | undefined {
    try {
      new Intl.DateTimeFormat("en", { timeZone: zone });
      return zone;
    } catch {
      return undefined;
    }
  }

  const zoned = $derived<ChartFormat>({ ...format, timeZone: knownZone(report.timeZone ?? "UTC") });
  const runs = $derived(
    panelRuns(report.panels).map((panels) => {
      const multiples = panels.length > 1;
      const first = panels[0].sentence;
      return {
        key: panels[0].id,
        panels,
        multiples,
        /** Small multiples that all carry one sentence say it once, under the grid. */
        sentence: multiples && first && panels.every((p) => p.sentence === first) ? first : null,
        valueExtents: multiples
          ? sharedValueExtents(panels.filter((p) => p.kind === "chart" && p.status === "ok"))
          : undefined,
      };
    })
  );
  const trackHeight = (multiples: boolean) =>
    displayMode === "fullscreen" ? 360 : multiples ? 80 : 240;
  const tableHeight = $derived(displayMode === "fullscreen" ? "max-h-[45vh]" : "max-h-[280px]");
  const colorMode = $derived(report.glucoseColorMode ?? LineColorMode.Continuous);
  const reportHeading = $derived(`h${headingLevel}`);

  function printsItsFigures(panel: ReportPanel): boolean {
    if (panel.kind === "stat_tiles") return true;
    const layers = panel.tracks.flatMap((t) => t.layers);
    const bars = layers[0];
    return (
      layers.length === 1 &&
      bars.mark === "bars" &&
      bars.bindings.stacked === true &&
      bars.bindings.orientation === "horizontal" &&
      bars.rows.length === 1
    );
  }
  const panelHeading = $derived(`h${headingLevel + 1}`);
</script>

{#snippet facts(panel: ReportPanel)}
  <dl
    class="grid grid-cols-2 gap-x-6 gap-y-3 @md:grid-cols-3 @3xl:grid-cols-6"
    data-testid="report-facts"
  >
    {#each panel.facts ?? [] as fact (fact.label)}
      {@const figure = formatReportFact(fact, zoned)}
      <div class="min-w-0">
        <dt class="truncate text-xs text-muted-foreground">{fact.label}</dt>
        <dd class="mt-0.5 text-base leading-tight font-semibold tabular-nums">
          {figure.text}{#if figure.unit}
            <span class="ml-1 text-xs font-normal text-muted-foreground">{figure.unit}</span>
          {/if}
        </dd>
        {#if figure.note}
          <dd class="mt-0.5 text-xs text-pretty text-muted-foreground">{figure.note}</dd>
        {/if}
      </div>
    {/each}
  </dl>
{/snippet}

<article class="@container flex flex-col gap-6" data-testid="report-view">
  {#if (report.spec.title && !embedded) || (report.warnings ?? []).length > 0}
    <header class="flex flex-col gap-1.5">
      {#if report.spec.title && !embedded}
        <svelte:element
          this={reportHeading}
          class="text-lg leading-tight font-semibold tracking-tight text-balance"
        >
          {report.spec.title}
        </svelte:element>
      {/if}
      {#each report.warnings ?? [] as warning (warning)}
        <p
          class="flex items-start gap-1.5 text-xs text-muted-foreground"
          role="status"
          data-testid="report-warning"
        >
          <TriangleAlert class="mt-px size-3.5 shrink-0 text-warning" aria-hidden="true" />
          <span>{warning}</span>
        </p>
      {/each}
    </header>
  {/if}
  {#each runs as run, r (run.key)}
    {#if run.multiples}
      <div
        class={["flex flex-col gap-4", r > 0 && "border-t border-border pt-6"]}
        data-testid="report-group"
        data-group={run.panels[0].group}
      >
        <div
          class="grid gap-x-6 gap-y-8 @2xl:grid-cols-2"
          data-testid="report-panels"
          data-layout="multiples"
        >
          {#each run.panels as panel (panel.id)}
            {@render section(panel, false, true, run.sentence, run.valueExtents)}
          {/each}
        </div>
        {#if run.sentence && !embedded}
          <p class="max-w-[65ch] text-sm text-pretty" data-testid="report-sentence">
            {run.sentence}
          </p>
        {/if}
      </div>
    {:else}
      {@render section(run.panels[0], r > 0, false, null, undefined)}
    {/if}
  {/each}
</article>

{#snippet section(
  panel: ReportPanel,
  divided: boolean,
  small: boolean,
  sharedSentence: string | null,
  valueExtents: Record<string, SharedSides> | undefined
)}
  {@const described = (panel.facts ?? []).length > 0 || !!panel.sentence}
  {@const named = !!heading || (!!panel.title && !embedded)}
  <section
    aria-labelledby={named ? `panel-${panel.id}` : undefined}
    class={[
      "flex min-w-0 flex-col gap-3",
      divided && "border-t border-border pt-6",
      small && "break-inside-avoid",
    ]}
    data-testid="report-panel"
  >
    {#if named || (panel.context && !embedded)}
      <div class="flex flex-col gap-0.5">
        {#if named}
          <svelte:element
            this={panelHeading}
            id="panel-{panel.id}"
            class="text-sm leading-tight font-semibold"
          >
            {#if heading}{@render heading(panel)}{:else}{panel.title}{/if}
          </svelte:element>
        {/if}
        {#if panel.context && !embedded}
          <p class="text-xs text-muted-foreground tabular-nums" data-testid="report-context">
            {panel.context}
          </p>
        {/if}
      </div>
    {/if}
    {#if panel.status !== "ok"}
      <!-- The sentence below says why. -->
    {:else if panel.kind === "chart"}
      <LayeredChart
        {panel}
        format={zoned}
        trackHeight={trackHeight(small)}
        lineColorMode={colorMode}
        labels={labels.chart}
        {legend}
        {valueExtents}
        emptyText={labels.noData}
        keysHint={labels.plotKeys}
        {ssr}
        {horizon}
        {layerColors}
        reachedText={labels.reached}
      />
    {:else if panel.kind === "comparison"}
      <ComparisonChart
        {panel}
        format={zoned}
        emptyText={labels.noData}
        figureText={comparisonFigureText}
      />
    {:else if panel.kind === "stat_tiles"}
      <StatTiles {panel} format={zoned} emptyText={labels.noData} />
    {:else if panel.kind === "table"}
      <DataTable
        {panel}
        format={zoned}
        heightClass={tableHeight}
        emptyText={labels.noData}
        onselect={
          onselectrow && (selectable?.(panel) ?? true)
            ? (row, i) => onselectrow(panel, row, i)
            : undefined
        }
        selected={selected?.panel === panel.id ? selected.row : null}
      />
    {/if}
    {@render controls?.(panel)}
    {#if described}
      <!-- Stat tiles, and one stacked bar's key, print the panel's figures already. -->
      {#if
        showFacts &&
        panel.status === "ok" &&
        !printsItsFigures(panel) &&
        (panel.facts ?? []).length > 0
      }
        {@render facts(panel)}
      {/if}
      {#if panel.sentence && !sharedSentence && !embedded}
        <p class="max-w-[65ch] text-sm text-pretty" data-testid="report-sentence">
          {panel.sentence}
        </p>
      {/if}
      {#if !embedded && panel.status === "ok" && panel.summary && panel.summary !== panel.sentence}
        <details class="group text-xs text-muted-foreground" data-testid="report-summary">
          <summary
            class="flex w-fit cursor-pointer list-none items-center gap-1 rounded-sm select-none [&::-webkit-details-marker]:hidden hover:text-foreground focus-visible:ring-2 focus-visible:ring-ring focus-visible:outline-hidden"
          >
            <ChevronRight
              class="size-3.5 shrink-0 transition-transform group-open:rotate-90 print:hidden motion-reduce:transition-none"
              aria-hidden="true"
            />
            {labels.fullSummary}
          </summary>
          <p class="mt-1.5 max-w-[80ch] whitespace-pre-line">{panel.summary}</p>
        </details>
      {/if}
    {:else if !embedded}
      <p class="max-w-[80ch] text-xs whitespace-pre-line text-muted-foreground">{panel.summary}</p>
    {/if}
  </section>
{/snippet}
