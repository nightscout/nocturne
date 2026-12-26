<!--
  A goal over time, as a custom report the API runs: the goal's fact over its own number of days, at each week, as a
  line, and the goal as dashed steps with each reached step marked. The chart runs on past today, with the time after
  today shaded, and the goal's pin where its step meets the due date. Every value is the API's. The goal's steps are in the chart's own ink, as the
  pin is on the strip, and the line of a fact with no colour is in muted ink, so the two are never one ink. A run that
  fails says so here, and the page around it stays.

  It awaits nothing, for the reason `readGoalsFirst` gives. The server's render gets the run from the page (`first`).
-->
<script lang="ts">
  import { ReportView } from "@nocturne/charts";
  import { readReport, type ChartHorizon, type LayerColors } from "@nocturne/charts/core";
  import type { CustomReportRunResponse, GoalView } from "@nocturne/api-client";
  import { getGoalTrajectory } from "#lib/api/goal-trajectory.remote.js";
  import { remoteErrorMessage } from "#lib/api/remote-error.js";
  import { customReportLabels } from "#lib/components/reports/custom/custom-report-labels.svelte.js";
  import SpecErrorList from "#lib/components/reports/custom/SpecErrorList.svelte";
  import { Skeleton } from "#lib/components/ui/skeleton/index.js";
  import { chartFormat, formatMediumDay } from "#lib/utils/formatting.js";
  import { getLocalDayBoundariesUtc } from "#lib/utils/timezone.js";
  import { pinHead } from "./goal-phrases.svelte.js";
  import {
    forCard,
    GOAL_LAYER,
    MEASURE_LAYER,
    trajectoryAhead,
    trajectoryRequest,
  } from "./goal-trajectory-spec.js";

  interface Props {
    goal: GoalView;
    /**
     * What the goal's run came to where the page waited for it: on the server, whose queries hold
     * no `current`.
     */
    first?: { value?: CustomReportRunResponse; error?: unknown };
  }

  const { goal, first }: Props = $props();

  const query = $derived(getGoalTrajectory(trajectoryRequest(goal)));
  const run = $derived(query.current ?? first?.value);
  const failure = $derived(query.error ?? first?.error);
  const read = $derived(run ? readReport(run.result) : null);
  const report = $derived(read ? forCard(read) : null);
  const errors = $derived(run?.errors ?? []);

  const layerColors = $derived<LayerColors>({
    [GOAL_LAYER]: null,
    ...(goal.color ? {} : { [MEASURE_LAYER]: "muted-foreground" }),
  });

  const horizon = $derived.by((): ChartHorizon | undefined => {
    const window = report?.panels[0]?.window;
    if (!window) return undefined;
    const now = window.to;
    // The API puts a due date at the start of that day in the person's time zone, which the report names.
    const due = goal.dueOn
      ? getLocalDayBoundariesUtc(goal.dueOn.slice(0, 10), report?.timeZone).start.getTime()
      : undefined;
    return {
      now,
      until: now + trajectoryAhead(due, now, now - window.from),
      nowLabel: "Today",
      mark:
        due !== undefined && goal.dueOn
          ? {
              at: due,
              label: `Due ${formatMediumDay(goal.dueOn)}`,
              pin: { layer: GOAL_LAYER, head: pinHead(goal) },
            }
          : undefined,
    };
  });
</script>

<div data-testid="goal-trajectory">
  {#if failure && !run}
    <p class="text-sm" role="alert">
      {remoteErrorMessage(failure, "Could not get the chart. Try again.")}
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
      legend={false}
      ssr
      {horizon}
      {layerColors}
    />
  {:else}
    <p class="text-sm text-muted-foreground" role="alert">
      The report data has a form that this page cannot show.
    </p>
  {/if}
</div>
