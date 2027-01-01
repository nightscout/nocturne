<script lang="ts">
  import { goto } from "$app/navigation";
  import { shownAddress } from "#lib/navigation/shown-address.js";
  import EventCohortBuilder from "#lib/components/reports/loop-analysis/EventCohortBuilder.svelte";
  import { loopAnalysisPath } from "#lib/components/reports/loop-analysis/loop-analysis-pages.svelte.js";
  import {
    eventResponseQuery,
    readEventResponse,
    withinLimits,
    withoutUnavailableEvents,
    writeEventResponse,
    type EventResponseState,
  } from "#lib/components/reports/loop-analysis/event-response-filter.js";
  import { getEventResponse } from "#lib/api/generated/loopAnalysis.generated.remote.js";
  import { getFoods } from "#lib/api/generated/foods.generated.remote.js";
  import { contextResource } from "#lib/hooks/resource-context.svelte.js";
  import { getLoopAnalysis } from "#lib/components/reports/loop-analysis/loop-analysis-context.svelte.js";
  import PageBodyLoading from "#lib/components/reports/loop-analysis/PageBodyLoading.svelte";
  import EventResponseBody from "#lib/components/reports/loop-analysis/EventResponseBody.svelte";

  const analysis = getLoopAnalysis();
  const events = $derived(readEventResponse(shownAddress().searchParams));
  const read = analysis.sent.over("getEventResponse", getEventResponse);
  const resource = contextResource(() => read(eventResponseQuery(analysis.query, events)), {
    errorTitle: "Cannot load the meals and events",
  });

  let cleanedFilters = $state<string[]>([]);

  // The food picker's catalogue, read only once the API says this viewer can filter by food.
  const canFilterByFood = $derived(
    resource.current != null &&
      !(resource.current.unavailableFilters ?? []).some((f) => f.filter === "foodIds")
  );
  const foods = $derived(canFilterByFood ? getFoods({}) : null);

  const navigate = (next: EventResponseState) =>
    goto(
      // eslint-disable-next-line svelte/no-navigation-without-resolve -- loopAnalysisPath resolves the path
      loopAnalysisPath("meals-and-events", writeEventResponse(next, shownAddress().searchParams)),
      {
        replace: true,
        reset: false,
      }
    );

  const setEvents = (next: EventResponseState) => {
    cleanedFilters = [];
    return navigate(next);
  };

  // Event kinds and filters this viewer cannot use, and values outside the limits, leave the URL once the API has answered.
  $effect(() => {
    const response = resource.current;
    if (!response) return;
    const unavailable = response.unavailableFilters?.map((f) => f.filter ?? "") ?? [];
    const available =
      withoutUnavailableEvents(events, response.unavailableAnchors ?? [], unavailable) ?? events;
    const limited = response.limits ? withinLimits(available, response.limits) : null;
    if (limited) cleanedFilters = limited.dropped;
    const next = limited?.state ?? available;
    if (next !== events) void navigate(next);
  });
</script>

{#if resource.current}
  <div class="space-y-6">
    <EventCohortBuilder
      value={events}
      onchange={setEvents}
      applied={resource.current.definition}
      limits={resource.current.limits}
      unavailableAnchors={resource.current.unavailableAnchors}
      unavailableFilters={resource.current.unavailableFilters}
      foods={foods?.current ?? null}
    />
    <EventResponseBody response={resource.current} {cleanedFilters} />
  </div>
{:else}
  <PageBodyLoading />
{/if}
