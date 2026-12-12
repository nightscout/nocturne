<!--
  A report under the reports layout's slots, beside the header's menu with the links the report adds to it
  (`reports/+layout.svelte`).
-->
<script lang="ts">
  import type { Component } from "svelte";
  import { createReportSlots } from "#lib/hooks/report-slots.svelte.js";
  import ReportActionsMenu from "./ReportActionsMenu.svelte";

  // The report's props type is unknown here, so any is the only type its props satisfy.
  let {
    report: Report,
    reportProps = {},
  }: {
    // eslint-disable-next-line @typescript-eslint/no-explicit-any
    report: Component<any>;
    reportProps?: Record<string, unknown>;
  } = $props();

  const slots = createReportSlots();
  const links = $derived(slots.menuLinks?.() ?? []);
</script>

<ReportActionsMenu print={async () => false} {links} />
<Report {...reportProps} />
