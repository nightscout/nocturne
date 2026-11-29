<!--
  A goal over time, as a custom report the API runs: the goal's fact over its own number of days, at each week, as a
  line, and the goal as dashed steps with each reached step marked. The chart runs on past today to the due date, with
  the time after today shaded. Every value is the API's.
-->
<script lang="ts">
  import { browser } from "$app/env";
  import { ReportView } from "@nocturne/charts";
  import { readReport, type ChartHorizon } from "@nocturne/charts/core";
  import type { GoalView } from "@nocturne/api-client";
  import { getGoalTrajectory } from "#lib/api/goal-trajectory.remote.js";
  import { inGoalInk, trajectoryEnd } from "./goal-trajectory-spec.js";
  import { remoteErrorMessage } from "#lib/api/remote-error.js";
  import { customReportLabels } from "#lib/components/reports/custom/custom-report-labels.svelte.js";
  import SpecErrorList from "#lib/components/reports/custom/SpecErrorList.svelte";
  import { Skeleton } from "#lib/components/ui/skeleton/index.js";
  import { chartFormat, formatMediumDate } from "#lib/utils/formatting.js";

  interface Props {
    goal: GoalView;
  }

  const { goal }: Props = $props();

  const since = $derived(Date.parse(goal.steps[0]?.agreedAt ?? goal.agreedAt ?? goal.createdAt));
  const due = $derived(goal.dueOn ? Date.parse(goal.dueOn) : undefined);
  const query = $derived(
    getGoalTrajectory({ goalId: goal.id, dataset: goal.dataset, field: goal.field, days: goal.days, since, dueOn: due })
  );
  // As GoalsPage reads the goals: the server waits for the run, so its render holds the chart.
  // svelte-ignore state_referenced_locally -- the server renders once, with the first goal's run
  const awaited = browser ? undefined : await query;
  const run = $derived(query.current ?? awaited);
  const read = $derived(run ? readReport(run.result) : null);
  const report = $derived(read ? inGoalInk(read) : null);
  const errors = $derived(run?.errors ?? []);

  const horizon = $derived.by((): ChartHorizon | undefined => {
    const now = report?.panels[0]?.window.to;
    if (now == null) return undefined;
    return {
      now,
      until: trajectoryEnd(due, now),
      nowLabel: "Today",
      mark: due !== undefined ? { at: due, label: `Due ${formatMediumDate(due)}` } : undefined,
    };
  });
</script>

<div data-testid="goal-trajectory">
  {#if query.error}
    <p class="text-sm" role="alert">{remoteErrorMessage(query.error, "Could not get the chart. Try again.")}</p>
  {:else if !run}
    <Skeleton class="h-60 w-full" />
  {:else if errors.length > 0}
    <SpecErrorList {errors} spec={run.spec} />
  {:else if report}
    <ReportView {report} format={chartFormat()} labels={customReportLabels()} headingLevel={3} facts={false} legend={false} ssr {horizon} />
  {:else}
    <p class="text-sm text-muted-foreground" role="alert">The report data has a form that this page cannot show.</p>
  {/if}
</div>
