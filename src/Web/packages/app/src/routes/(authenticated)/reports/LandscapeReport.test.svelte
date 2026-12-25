<!-- A report that prints sideways, for the layout to print. -->
<script module lang="ts">
  /** What the report reads before it prints. */
  export const slow = { reading: Promise.resolve() };
</script>

<script lang="ts">
  import {
    setReportPrintMeta,
    setReportPrintPreparation,
  } from "#lib/components/reports/print/report-print.svelte.js";

  setReportPrintMeta(() => ({ orientation: "landscape" }));
  setReportPrintPreparation(() => slow.reading);
</script>

<p>Wide report</p>
