<!-- A report that prints sideways, for the layout to print. -->
<script lang="ts">
  import { setReportPrintMeta } from "#lib/components/reports/print/report-print.svelte.js";

  setReportPrintMeta(() => ({ orientation: "landscape" }));
</script>

<p>Wide report</p>
