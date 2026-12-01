<!-- A report under the reports layout's print context, which a test reads from `printContexts`. -->
<script module lang="ts">
  import type { ReportPrintContext } from "./print/report-print.svelte.js";

  export const printContexts: ReportPrintContext[] = [];
</script>

<script lang="ts">
  import type { Component } from "svelte";
  import { createReportPrintContext } from "./print/report-print.svelte.js";

  let { report: Report }: { report: Component } = $props();

  printContexts.push(createReportPrintContext());
</script>

<Report />
