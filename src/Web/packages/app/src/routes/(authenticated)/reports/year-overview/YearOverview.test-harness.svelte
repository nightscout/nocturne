<script lang="ts">
  import { createReportPrintContext } from "#lib/components/reports/print/report-print.svelte.js";
  import { untrack } from "svelte";
  import { page } from "$app/state";
  import type { PageOpening } from "#lib/reports/opening.js";
  import YearOverview from "./+page.svelte";
  import { Button } from "#lib/components/ui/button/index.js";
  const print = createReportPrintContext();
  let { settle, opening = null }: { settle?: () => Promise<void>; opening?: PageOpening | null } =
    $props();
  untrack(() => (page.data.opening = opening));
  let prepared = $state(false);
  async function prepare() {
    print.printing = true;
    try {
      await print.prepare();
      await settle?.();
      prepared = true;
    } finally {
      print.printing = false;
    }
  }
</script>

<YearOverview />
<Button variant="outline" size="sm" onclick={prepare}>Prepare print</Button>
<output data-testid="print-ready">{prepared}</output>
<output data-testid="print-orientation">{print.meta.orientation}</output>
