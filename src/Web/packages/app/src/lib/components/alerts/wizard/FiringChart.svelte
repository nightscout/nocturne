<script lang="ts">
  import type { AlertReplayEventKind, AlertRuleSeverity } from "@nocturne/api-client";
  import { createChartDataEngine } from "#lib/components/dashboard/glucose-chart/engine/chart-data-engine.svelte.js";
  import ReplayChartPlot from "../ReplayChartPlot.svelte";
  import { legendForRules } from "../replaySeries";
  import type { ConditionNode } from "../types";

  interface Props {
    /** When the alert would have started. */
    at: Date;
    kind: AlertReplayEventKind;
    severity: AlertRuleSeverity;
    /** The alert's condition, which decides the series drawn beside glucose. */
    condition: ConditionNode;
  }

  let { at, kind, severity, condition }: Props = $props();

  const HOURS_BEFORE = 3;
  const HOURS_AFTER = 2;
  const HOUR_MS = 60 * 60 * 1000;

  const legend = $derived(legendForRules([condition]));
  const marker = $derived({
    ev: { at: at.toISOString(), severity, kind, ruleId: "draft" },
    tMs: at.getTime(),
  });
  const atMs = $derived(at.getTime());
</script>

<div class="relative rounded-md border bg-background p-1" data-testid="alert-firing-chart">
  {#key atMs}
    <ReplayChartPlot
      range={{
        from: new Date(atMs - HOURS_BEFORE * HOUR_MS),
        to: new Date(Math.min(atMs + HOURS_AFTER * HOUR_MS, Date.now())),
      }}
      chartEngine={({ range, onSettled }) =>
        createChartDataEngine({ dateRange: range, enablePredictions: false, onSettled })
      }
      skeleton
      heightClass="h-[220px]"
      padding={{ left: 40, right: 12, top: 8, bottom: 30 }}
      {legend}
      overlay={{ firedMarkers: [marker], currentDate: at }}
    />
  {/key}
</div>
