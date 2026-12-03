<!--
  Panels of one of the API's report templates, run over a report page's range in the viewer's glucose unit and drawn
  inside the page: the drawings and their keys only, as the page around them names and explains them. The page's
  "Open as custom report" opens the same template over the same range, so the builder shows this chart. A run that
  fails says so here, and the page around it stays.
-->
<script lang="ts">
  import { ReportView } from "@nocturne/charts";
  import { readReport } from "@nocturne/charts/core";
  import { getTemplateRun } from "#lib/api/report-template-run.remote.js";
  import type { DateRangeInput } from "#lib/api/report-range.js";
  import { remoteErrorMessage } from "#lib/api/remote-error.js";
  import { customReportLabels } from "#lib/components/reports/custom/custom-report-labels.svelte.js";
  import SpecErrorList from "#lib/components/reports/custom/SpecErrorList.svelte";
  import { Skeleton } from "#lib/components/ui/skeleton/index.js";
  import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";
  import { chartFormat } from "#lib/utils/formatting.js";

  interface Props {
    /** The template's id, as the API names it. */
    template: string;
    /** The ids of the template's panels to draw, in the template's order. */
    panels: readonly string[];
    /** The page's range. */
    range: DateRangeInput;
  }

  const { template, panels, range }: Props = $props();

  const query = $derived(getTemplateRun({ ...range, template, units: glucoseUnits.current }));
  const run = $derived(query.current);
  const errors = $derived(run?.errors ?? []);
  const read = $derived(run ? readReport(run.result) : null);
  const report = $derived(read ? { ...read, panels: read.panels.filter((p) => panels.includes(p.id)) } : null);
</script>

<div data-testid="template-chart" data-template={template}>
  {#if query.error && !run}
    <p class="text-sm" role="alert">{remoteErrorMessage(query.error, "Could not get the chart. Try again.")}</p>
  {:else if !run}
    <Skeleton class="h-60 w-full" />
  {:else if errors.length > 0}
    <SpecErrorList {errors} spec={run.spec} />
  {:else if report}
    <ReportView {report} format={chartFormat()} labels={customReportLabels()} headingLevel={3} facts={false} embedded />
  {:else}
    <p class="text-sm text-muted-foreground" role="alert">The report data has a form that this page cannot show.</p>
  {/if}
</div>
