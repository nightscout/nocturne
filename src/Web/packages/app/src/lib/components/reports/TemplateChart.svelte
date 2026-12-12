<!--
  Panels of one of the API's report templates, run over a report page's range in the viewer's glucose unit and drawn
  inside the page: the drawings and their keys only, as the page around them names and explains them. A template that
  compares two periods compares the page's. The page's "Open as custom report" opens the same template over the same
  range and periods, so the builder shows this chart. A run that fails says so here, and the page around it stays.
-->
<script lang="ts">
  import type { Snippet } from "svelte";
  import { GlucoseUnitsPreference } from "@nocturne/api-client";
  import { ReportView } from "@nocturne/charts";
  import { readReport, type ReportResult } from "@nocturne/charts/core";
  import { getTemplateRun } from "#lib/api/report-template-run.remote.js";
  import type { DateRangeInput } from "#lib/api/report-range.js";
  import { isStringEnumMember } from "#lib/components/alerts/types.js";
  import { remoteErrorMessage } from "#lib/api/remote-error.js";
  import { customReportLabels } from "#lib/components/reports/custom/custom-report-labels.svelte.js";
  import SpecErrorList from "#lib/components/reports/custom/SpecErrorList.svelte";
  import { Skeleton } from "#lib/components/ui/skeleton/index.js";
  import type { ComparedPeriods } from "#lib/components/reports/custom/workspace/open-as-custom.js";
  import { comparisonFigureText } from "#lib/components/reports/comparison-figure-text.js";
  import { carbRatioFormat, glucoseUnits } from "#lib/stores/appearance-store.svelte.js";
  import { chartFormat } from "#lib/utils/formatting.js";

  interface Props {
    /** The template's id, as the API names it. */
    template: string;
    /** The ids of the template's panels to draw, in the template's order. */
    panels: readonly string[];
    /** The page's range; none runs the template's own, or for a comparison, none. */
    range?: DateRangeInput;
    /** The periods the template's comparisons compare, in place of its own. */
    periods?: ComparedPeriods;
    /** What the page says under the drawings about the run, such as why it has no time zone. */
    children?: Snippet<[ReportResult]>;
  }

  const { template, panels, range = {}, periods, children }: Props = $props();

  const query = $derived(
    getTemplateRun({
      ...range,
      template,
      units: isStringEnumMember(GlucoseUnitsPreference, glucoseUnits.current)
        ? glucoseUnits.current
        : undefined,
      ...(periods ? { periods } : {}),
    })
  );
  const run = $derived(query.current);
  const errors = $derived(run?.errors ?? []);
  const read = $derived(run ? readReport(run.result) : null);
  const report = $derived(
    read ? { ...read, panels: read.panels.filter((p) => panels.includes(p.id)) } : null
  );
</script>

<div data-testid="template-chart" data-template={template}>
  {#if query.error && !run}
    <p class="text-sm" role="alert">
      {remoteErrorMessage(query.error, "Could not get the chart. Try again.")}
    </p>
  {:else if !run}
    <Skeleton class="h-60 w-full" />
  {:else if errors.length > 0}
    <SpecErrorList {errors} spec={run.spec} />
  {:else if report}
    <ReportView
      {report}
      format={chartFormat()}
      labels={customReportLabels()}
      headingLevel={3}
      facts={false}
      embedded
      comparisonFigureText={comparisonFigureText(carbRatioFormat.current)}
    />
    {@render children?.(report)}
  {:else}
    <p class="text-sm text-muted-foreground" role="alert">
      The report data has a form that this page cannot show.
    </p>
  {/if}
</div>
