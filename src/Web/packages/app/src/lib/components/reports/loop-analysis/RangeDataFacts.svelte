<!--
  Facts about the data of a Loop Analysis range, stated beside the figures they bear on: how many meals
  were logged with carbs and how many rises had no carbs logged, how much of the range has CGM
  readings, and the DIA that a calculated insulin on board used. Each line states what the data shows,
  never what it means for a setting.
-->
<script lang="ts">
  import type { MealAnnouncementProfile, SettingsEvidenceDiaSpan } from "#lib/api/index.js";
  import { formatLocale, formatMediumDateTime } from "#lib/utils/formatting.js";
  import { plural } from "#lib/utils/plural.js";
  import Info from "@lucide/svelte/icons/info";

  interface Props {
    mealAnnouncement?: MealAnnouncementProfile | null;
    cgmActivePercent?: number | null;
    /** Only the pages whose figures rest on the insulin on board curve pass these. */
    diaSpans?: SettingsEvidenceDiaSpan[] | null;
  }

  let { mealAnnouncement = null, cgmActivePercent = null, diaSpans = null }: Props = $props();

  const oneDecimal = (v: number) => v.toLocaleString(formatLocale(), { maximumFractionDigits: 1 });
  const meals = $derived(mealAnnouncement);
  const rises = $derived(meals?.unannouncedRises ?? 0);
  const spans = $derived(diaSpans ?? []);
  const singleDia = $derived(spans.length === 1 ? spans[0] : null);
  const spanDates = (span: SettingsEvidenceDiaSpan) =>
    `${formatMediumDateTime(span.from)} to ${formatMediumDateTime(span.to)}`;
</script>

{#if meals || cgmActivePercent != null || spans.length > 0}
  <ul class="space-y-1.5 px-1 text-sm text-muted-foreground" aria-label="About the data in this range" data-testid="loop-analysis-range-facts">
    {#if meals}
      <li class="flex items-start gap-2" data-testid="loop-analysis-meal-announcement">
        <Info class="mt-0.5 size-4 shrink-0" aria-hidden="true" />
        <span>
          In this range: {plural(meals.loggedMeals ?? 0, ["# logged meal", "# logged meals"])} and
          {plural(rises, ["# rise with no logged carbs", "# rises with no logged carbs"])}.
          {#if rises > 0}
            {plural(meals.unannouncedRisesWithManualBolus ?? 0, [
              "# of these rises has a manual bolus in the 60 minutes before it starts or the 15 minutes after.",
              "# of these rises have a manual bolus in the 60 minutes before they start or the 15 minutes after.",
            ])}
          {/if}
          Logged meals each day: {oneDecimal(meals.loggedMealsPerDay ?? 0)}. Rises with no logged carbs each day:
          {oneDecimal(meals.unannouncedRisesPerDay ?? 0)}.
          <span class="block text-xs">
            A logged meal has 10 g of carbs or more. Carb entries less than 30 minutes apart count as one meal.
            A rise with no logged carbs is a fast glucose increase with no carbs logged near it.
          </span>
        </span>
      </li>
    {/if}
    {#if cgmActivePercent != null}
      <li class="flex items-start gap-2" data-testid="loop-analysis-cgm-coverage">
        <Info class="mt-0.5 size-4 shrink-0" aria-hidden="true" />
        <span>CGM readings cover {Math.round(cgmActivePercent)}% of this range.</span>
      </li>
    {/if}
    {#if spans.length > 0}
      <li class="flex items-start gap-2" data-testid="loop-analysis-dia">
        <Info class="mt-0.5 size-4 shrink-0" aria-hidden="true" />
        {#if singleDia}
          <span>
            {#if singleDia.hours == null}
              Your settings set no DIA for this range.
            {:else}
              {plural(singleDia.hours, [
                "Insulin on board that Nocturne calculates uses a DIA of # hour from your settings.",
                "Insulin on board that Nocturne calculates uses a DIA of # hours from your settings.",
              ])}
            {/if}
            Insulin on board that your loop reports uses the DIA of your loop.
          </span>
        {:else}
          <span>
            Insulin on board that Nocturne calculates uses the DIA from your settings at each time.
            {plural(spans.length, ["This range has # DIA period:", "This range has # DIA periods:"])}
            <span class="block">
              {#each spans as span (span.from)}
                <span class="block">
                  {spanDates(span)}:
                  {#if span.hours == null}no DIA set{:else}{plural(span.hours, ["# hour", "# hours"])}{/if}
                </span>
              {/each}
            </span>
            Insulin on board that your loop reports uses the DIA of your loop.
          </span>
        {/if}
      </li>
    {/if}
  </ul>
{/if}
