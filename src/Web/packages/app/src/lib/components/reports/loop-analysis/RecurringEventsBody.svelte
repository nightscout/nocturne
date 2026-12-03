<!--
  The Recurring events page body: each fixed rule's count over the range, the circumstance its
  occurrences share most, when in the day they occurred and the latest of them. The page states what
  occurred, never what it means for a setting, so no count is graded by color.
-->
<script lang="ts">
  import { resolve } from "$app/paths";
  import { BarChart } from "layerchart";
  import {
    LoopAnalysisSeries,
    RecurringEventsWithheldReason,
    type RecurringEventOccurrence,
    type RecurringEventResult,
    type RecurringEventsReport,
  } from "#lib/api/index.js";
  import { plural } from "#lib/utils/plural.js";
  import { startOfDay } from "#lib/utils/date-range.js";
  import { formatMediumDate, formatWeekdayDate, hourLabel, time } from "#lib/utils/formatting.js";
  import ArrowUpRight from "@lucide/svelte/icons/arrow-up-right";
  import Clock from "@lucide/svelte/icons/clock";
  import EyeOff from "@lucide/svelte/icons/eye-off";
  import NoTimeZone from "#lib/components/reports/NoTimeZone.svelte";
  import { loopAnalysisTimeZoneNeed } from "./time-zone-need.svelte";
  import IgnoredFiltersNotice from "./IgnoredFiltersNotice.svelte";
  import { atMinute, twoPlaces } from "./daily-profile-view";
  import { loopAnalysisMark } from "./loop-analysis-tour.svelte";
  import {
    breakdownLines,
    eventName,
    howFound,
    mealAnnouncementText,
    notCheckedText,
    occurrenceFigures,
    RECURRING_EVENT_ORDER,
  } from "./recurring-events-labels.svelte";

  let { response }: { response: RecurringEventsReport } = $props();

  /** The latest occurrences listed on each card. */
  const LATEST = 10;

  const clamped = $derived(response.withheldReason === RecurringEventsWithheldReason.HistoryClamped);
  const withheld = $derived(
    response.withheldReason === RecurringEventsWithheldReason.ReadScopes ||
      (response.withheldSeries ?? []).includes(LoopAnalysisSeries.RecurringEvents)
  );
  const rules = $derived(response.rules);
  const primary = $derived(response.primary ?? null);
  const comparison = $derived(response.comparison ?? null);

  const ordered = $derived(
    [...(primary?.events ?? [])].sort(
      (a, b) => RECURRING_EVENT_ORDER.indexOf(a.kind!) - RECURRING_EVENT_ORDER.indexOf(b.kind!)
    )
  );
  const found = $derived(ordered.filter((e) => e.notCheckedReason == null && (e.count ?? 0) > 0));
  const notFound = $derived(ordered.filter((e) => e.notCheckedReason == null && (e.count ?? 0) === 0));
  const notChecked = $derived(ordered.filter((e) => e.notCheckedReason != null));

  const compared = (event: RecurringEventResult) => comparison?.events?.find((e) => e.kind === event.kind);

  const crossesYear = $derived(
    (response.primaryRange?.startDate ?? "").slice(0, 4) !== (response.primaryRange?.endDate ?? "").slice(0, 4)
  );
  const occurrenceDate = (o: RecurringEventOccurrence) => {
    const day = startOfDay(o.date ?? "");
    return crossesYear ? formatMediumDate(day) : formatWeekdayDate(day);
  };
  const minuteOf = (clock: string | undefined) => {
    const [h, m] = (clock ?? "00:00").split(":").map(Number);
    return h * 60 + m;
  };

  const perWeek = (event: RecurringEventResult | undefined) =>
    event?.perWeek == null ? "–" : twoPlaces(event.perWeek);

  const byHour = (event: RecurringEventResult) => (event.byHour ?? []).map((count, hour) => ({ hour, count }));
  const hourTick = (hour: number) => (hour % 6 === 0 ? hourLabel(atMinute(hour * 60)) : "");
</script>

{#if response.timeZoneUnavailableReason}
  <NoTimeZone reason={response.timeZoneUnavailableReason}>{loopAnalysisTimeZoneNeed()}</NoTimeZone>
{:else}
  <div class="space-y-6">
    <IgnoredFiltersNotice ignored={response.ignoredFilters} />

    {#if clamped}
      <div class="flex flex-col items-center gap-3 rounded-lg border border-dashed px-6 py-10 text-center text-muted-foreground">
        <Clock class="size-10 opacity-50" />
        <p class="font-medium text-foreground">
          {plural(response.historyWindowHours ?? 0, ["This page needs more than the last hour", "This page needs more than the last # hours"])}
        </p>
        <p class="max-w-prose text-sm">
          This page counts events over days and weeks, and each rule reads the hours before an event.
          {plural(response.historyWindowHours ?? 0, [
            "You can see only the last hour, so the page shows no counts.",
            "You can see only the last # hours, so the page shows no counts.",
          ])}
        </p>
      </div>
    {:else if withheld || primary == null}
      <div class="flex flex-col items-center gap-3 rounded-lg border border-dashed px-6 py-10 text-center text-muted-foreground">
        <EyeOff class="size-10 opacity-50" />
        <p class="font-medium text-foreground">Your access does not include the data for this page</p>
        <p class="max-w-prose text-sm">
          Recurring events uses glucose, the delivered insulin and the logged carbs together. It shows only
          if you have access to glucose and treatments.
        </p>
      </div>
    {:else}
      <ul class="space-y-1 px-1 text-sm text-muted-foreground" {@attach loopAnalysisMark("loop-analysis-recurring-events.data")}>
        <li>
          {#if primary.glucoseCoverage == null}
            There is no analyzed time in this range.
          {:else}
            CGM readings cover {Math.round(primary.glucoseCoverage * 100)}% of the analyzed time.
          {/if}
        </li>
        <li>{mealAnnouncementText(primary.mealAnnouncement)}</li>
      </ul>

      {#if found.length > 0}
        <section class="space-y-3" aria-labelledby="recurring-events-found">
          <h3 id="recurring-events-found" class="px-1 font-medium">Found in this range</h3>
          {#each found as event, i (event.kind)}
            {@const lines = breakdownLines(event.breakdown, event.count ?? 0, rules)}
            {@const other = compared(event)}
            <article
              class="space-y-3 rounded-lg border bg-card p-3 @md:p-4"
              aria-labelledby="recurring-event-{event.kind}"
              data-testid="recurring-event-{event.kind}"
              {@attach i === 0 ? loopAnalysisMark("loop-analysis-recurring-events.event") : undefined}
            >
              <div class="flex flex-wrap items-baseline justify-between gap-x-4 gap-y-1">
                <h4 id="recurring-event-{event.kind}" class="font-medium">{eventName(event.kind)}</h4>
                <p class="text-sm tabular-nums">
                  <span class="font-medium">{plural(event.count ?? 0, ["# time", "# times"])}</span>
                  <span class="text-muted-foreground">, {perWeek(event)} each week</span>
                </p>
              </div>
              {#if other != null}
                <p class="text-sm text-muted-foreground tabular-nums">
                  {#if other.notCheckedReason != null}
                    Compared range: not checked.
                  {:else}
                    Compared range: {plural(other.count ?? 0, ["# time", "# times"])}, {perWeek(other)} each week.
                  {/if}
                </p>
              {/if}
              {#if event.mealsPartlyLogged}
                <p class="text-sm text-muted-foreground">Only some meals are logged with carbs. This count includes only the logged meals.</p>
              {/if}
              {#each lines as line (line)}
                <p class="text-sm">{line}</p>
              {/each}

              <div class="h-20 w-full" role="img" aria-label="{eventName(event.kind)} by hour of the day">
                <BarChart
                  data={byHour(event)}
                  x="hour"
                  series={[{ key: "count", color: "var(--chart-2)", label: "Events" }]}
                  props={{ xAxis: { format: hourTick } }}
                  padding={{ top: 4, right: 8, bottom: 20, left: 24 }}
                />
              </div>

              <details class="text-sm">
                <summary class="cursor-pointer text-muted-foreground">How this is found</summary>
                <p class="mt-1 max-w-prose text-muted-foreground">{howFound(event.kind, rules)}</p>
              </details>

              <div class="space-y-1.5">
                <h5 class="text-sm font-medium">{plural(Math.min(LATEST, event.occurrences?.length ?? 0), ["The most recent event", "The # most recent events"])}</h5>
                <ul class="divide-y rounded-md border" {@attach i === 0 ? loopAnalysisMark("loop-analysis-recurring-events.occurrences") : undefined}>
                  {#each (event.occurrences ?? []).slice(0, LATEST) as occurrence, j (`${occurrence.date}${occurrence.time}${j}`)}
                    <li>
                      <a
                        href={resolve(`reports/day-in-review?date=${occurrence.date ?? ""}&time=${occurrence.time ?? ""}`)}
                        class="flex flex-wrap items-center gap-x-3 gap-y-1 px-3 py-2 text-sm hover:bg-muted/50"
                      >
                        <span class="min-w-24 font-medium @md:min-w-32">{occurrenceDate(occurrence)}</span><span class="sr-only">, </span>
                        <span class="min-w-16 tabular-nums">{time(atMinute(minuteOf(occurrence.time)))}</span><span class="sr-only">, </span>
                        <span class="flex-1 text-muted-foreground tabular-nums">{occurrenceFigures(occurrence).join(" · ")}</span>
                        <span class="sr-only">. Open in Day in review</span>
                        <ArrowUpRight class="size-4 text-muted-foreground" aria-hidden="true" />
                      </a>
                    </li>
                  {/each}
                </ul>
              </div>
            </article>
          {/each}
        </section>
      {/if}

      {#if notFound.length > 0}
        <section class="space-y-2" aria-labelledby="recurring-events-not-found">
          <h3 id="recurring-events-not-found" class="px-1 font-medium">Not found in this range</h3>
          <ul class="divide-y rounded-lg border">
            {#each notFound as event (event.kind)}
              <li class="space-y-1 px-3 py-2 text-sm" data-testid="recurring-event-{event.kind}">
                <p class="font-medium">{eventName(event.kind)}</p>
                {#if event.mealsPartlyLogged}
                  <p class="text-muted-foreground">Only some meals are logged with carbs. The report checked only the logged meals.</p>
                {/if}
                <details>
                  <summary class="cursor-pointer text-muted-foreground">How this is found</summary>
                  <p class="mt-1 max-w-prose text-muted-foreground">{howFound(event.kind, rules)}</p>
                </details>
              </li>
            {/each}
          </ul>
        </section>
      {/if}

      {#if notChecked.length > 0}
        <section class="space-y-2" aria-labelledby="recurring-events-not-checked">
          <h3 id="recurring-events-not-checked" class="px-1 font-medium">Not checked</h3>
          <ul class="divide-y rounded-lg border">
            {#each notChecked as event (event.kind)}
              <li class="space-y-1 px-3 py-2 text-sm" data-testid="recurring-event-{event.kind}">
                <p class="font-medium">{eventName(event.kind)}</p>
                <p class="text-muted-foreground">{notCheckedText(event.notCheckedReason)}</p>
              </li>
            {/each}
          </ul>
        </section>
      {/if}
    {/if}
  </div>
{/if}
