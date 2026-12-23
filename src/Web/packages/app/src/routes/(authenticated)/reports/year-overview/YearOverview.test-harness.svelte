<script lang="ts">
  import { createReportPrintContext } from "#lib/components/reports/print/report-print.svelte.js";
  import type { ComponentProps } from "svelte";
  import YearOverview from "./+page.svelte";
  import { Button } from "#lib/components/ui/button/index.js";
  const print = createReportPrintContext();
  type Opening = ComponentProps<typeof YearOverview>["data"]["opening"];
  let { settle, opening = null }: { settle?: () => Promise<void>; opening?: Opening } = $props();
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

<YearOverview data={{ opening } as ComponentProps<typeof YearOverview>["data"]} />
<Button variant="outline" size="sm" onclick={prepare}>Prepare print</Button>
<output data-testid="print-ready">{prepared}</output>
