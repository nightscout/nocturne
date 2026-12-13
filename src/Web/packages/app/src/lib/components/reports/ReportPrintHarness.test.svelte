<!--
  A report under the reports layout's print context, which a test reads from `printContexts`. Given a title, the report
  sits under the layout's print header and inside its content wrapper (`ReportContent.svelte`), so a test measures
  what the layout prints.
-->
<script module lang="ts">
  import type { ReportPrintContext, ReportPrintMeta } from "./print/report-print.svelte.js";

  export const printContexts: ReportPrintContext[] = [];
</script>

<script lang="ts">
  import type { Component } from "svelte";
  import { createReportPrintContext } from "./print/report-print.svelte.js";
  import ReportContent from "./ReportContent.svelte";
  import ReportPrintHeader from "./print/ReportPrintHeader.svelte";

  let {
    report: Report,
    title,
    period,
  }: {
    report: Component;
    title?: string;
    period?: ReportPrintMeta["period"];
  } = $props();

  printContexts.push(createReportPrintContext());
</script>

{#if title}
  <div class="@container" data-testid="printed-report">
    <ReportPrintHeader {title} {period} />
    <ReportContent padded>
      <Report />
    </ReportContent>
  </div>
{:else}
  <Report />
{/if}
