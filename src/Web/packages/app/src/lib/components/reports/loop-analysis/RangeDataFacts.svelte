<!--
  Facts about the data of a Loop Analysis range, stated beside the figures they bear on: how many meals
  were logged with carbs and how many rises had no carbs logged in the analysed time, how much of the
  range has CGM readings, and the DIA its insulin on board was read with. Each line states what the
  data shows and the rule that found it, never what it means for a setting.
-->
<script lang="ts">
  import type {
    MealAnnouncementProfile,
    MealAnnouncementRules,
    SettingsEvidenceDiaSpan,
    SettingsEvidenceInsulinAction,
  } from "#lib/api/index.js";
  import {
    bgLabel,
    formatLocale,
    formatWeekdayDate,
    time,
    bgText,
    wholePercent,
  } from "#lib/utils/formatting.js";
  import { startOfDay } from "#lib/utils/date-range.js";
  import { plural } from "#lib/utils/plural.js";
  import Info from "@lucide/svelte/icons/info";
  import { atMinute } from "./daily-profile-view";
  import { clockToMinute } from "./event-response-filter";

  interface Props {
    mealAnnouncement?: MealAnnouncementProfile | null;
    rules?: MealAnnouncementRules | null;
    /** The page counted only the rises the loop answered with extra insulin. */
    corroboratedOnly?: boolean;
    cgmActivePercent?: number | null;
    /** Only the pages whose figures rest on the insulin on board curve pass this. */
    insulinAction?: SettingsEvidenceInsulinAction | null;
  }

  let {
    mealAnnouncement = null,
    rules = null,
    corroboratedOnly = false,
    cgmActivePercent = null,
    insulinAction = null,
  }: Props = $props();

  const oneDecimal = (v: number) => v.toLocaleString(formatLocale(), { maximumFractionDigits: 1 });
  const shownDays = (v: number) => Number(v.toFixed(1));
  const minutes = (ms: number | undefined) => (ms ?? 0) / 60_000;
  const hours = (ms: number | undefined) => (ms ?? 0) / 3_600_000;
  const localAt = (date: string | undefined, clock: string | undefined) =>
    `${formatWeekdayDate(startOfDay(date ?? ""))}, ${time(atMinute(clockToMinute(clock ?? "") ?? 0))}`;

  const meals = $derived(mealAnnouncement);
  const rises = $derived(meals?.unannouncedRises ?? 0);
  const withBolus = $derived(meals?.unannouncedRisesWithManualBolus ?? 0);

  const action = $derived(insulinAction);
  const ownDias = $derived(action?.ownDias ?? []);
  const settingsDias = $derived(action?.settingsDias ?? []);
  const singleSettingsDia = $derived(settingsDias.length === 1 ? settingsDias[0] : null);
  const noOwnDiaBoluses = $derived(action?.settingsDiaBoluses ?? 0);
  const noOwnDiaTempBasals = $derived(action?.settingsDiaTempBasals ?? 0);
  const showDia = $derived(action != null && (action.calculatedIob || action.deviceIob));
</script>

{#snippet spanDia(span: SettingsEvidenceDiaSpan)}
  {#if span.hours == null}no DIA set{:else}{plural(span.hours, ["# hour", "# hours"])}{/if}
{/snippet}

{#if meals || cgmActivePercent != null || showDia}
  <ul
    class="space-y-1.5 px-1 text-sm text-muted-foreground"
    aria-label="About the data in this range"
    data-testid="loop-analysis-range-facts"
  >
    {#if meals}
      <li class="flex items-start gap-2" data-testid="loop-analysis-meal-announcement">
        <Info class="mt-0.5 size-4 shrink-0" aria-hidden="true" />
        <span>
          {plural(shownDays(meals.days ?? 0), [
            "In the analyzed time (# day):",
            "In the analyzed time (# days):",
          ])}
          {plural(meals.loggedMeals ?? 0, ["# logged meal", "# logged meals"])} and
          {plural(rises, ["# rise with no logged carbs", "# rises with no logged carbs"])}.
          {#if rises === 1}
            {#if withBolus === 1}The rise has a manual bolus near its start.{:else}The rise has no
              manual bolus near its start.{/if}
          {:else if rises > 1}
            {plural(withBolus, [
              "# of these rises has a manual bolus near its start.",
              "# of these rises have a manual bolus near their start.",
            ])}
          {/if}
          {#if meals.loggedMealsPerDay != null && meals.unannouncedRisesPerDay != null}
            Logged meals each day: {oneDecimal(meals.loggedMealsPerDay)}. Rises with no logged carbs
            each day:
            {oneDecimal(meals.unannouncedRisesPerDay)}.
          {/if}
          {#if rules}
            <span class="block text-xs">
              A logged meal has {rules.minimumMealGrams} g of carbs or more. Carb entries
              {plural(minutes(rules.mealMergeMs), ["# minute or less", "# minutes or less"])} after the
              first entry of a meal are part of that meal. A rise with no logged carbs is an increase
              of {bgText(rules.riseMgdl ?? 0)}
              {bgLabel()} or more in
              {plural(minutes(rules.riseWindowMs), ["# minute", "# minutes"])} after glucose stays steady
              for
              {plural(minutes(rules.stableMs), ["# minute", "# minutes"])}. No carbs are logged from
              {plural(hours(rules.carbsBeforeMs), ["# hour", "# hours"])} before the rise to
              {plural(minutes(rules.carbsAfterMs), ["# minute", "# minutes"])} after it, and no carbs
              are on board.
              {#if corroboratedOnly}The page counts only rises with extra loop insulin.{/if}
              A manual bolus is near the start of a rise from {plural(
                minutes(rules.bolusBeforeRiseMs),
                ["# minute", "# minutes"]
              )}
              before the rise to {plural(minutes(rules.bolusAfterRiseMs), [
                "# minute",
                "# minutes",
              ])} after it.
            </span>
          {/if}
        </span>
      </li>
    {/if}
    {#if cgmActivePercent != null}
      <li class="flex items-start gap-2" data-testid="loop-analysis-cgm-coverage">
        <Info class="mt-0.5 size-4 shrink-0" aria-hidden="true" />
        <span>CGM readings cover {wholePercent(cgmActivePercent)} of this range.</span>
      </li>
    {/if}
    {#if action && showDia}
      <li class="flex items-start gap-2" data-testid="loop-analysis-dia">
        <Info class="mt-0.5 size-4 shrink-0" aria-hidden="true" />
        <span class="space-y-1">
          {#if action.calculatedIob}
            {#if ownDias.length > 0}
              <span class="block" data-testid="loop-analysis-dia-own">
                Some insulin records in this range have their own DIA. Nocturne uses that DIA for
                their insulin on board:
                {#each ownDias as own (own.hours)}
                  <span class="block">
                    {plural(own.hours ?? 0, ["# hour", "# hours"])}: {plural(own.boluses ?? 0, [
                      "# bolus",
                      "# boluses",
                    ])} and
                    {plural(own.tempBasals ?? 0, ["# temp basal", "# temp basals"])}
                  </span>
                {/each}
              </span>
            {/if}
            <span class="block" data-testid="loop-analysis-dia-settings">
              For insulin with no DIA of its own, Nocturne uses the DIA from your settings.
              {plural(noOwnDiaBoluses, ["This range has # bolus", "This range has # boluses"])} and
              {plural(noOwnDiaTempBasals, ["# temp basal", "# temp basals"])} with no DIA of their own.
              {#if singleSettingsDia}
                DIA from your settings in this range: {@render spanDia(singleSettingsDia)}.
              {:else if settingsDias.length > 1}
                DIA from your settings in this range:
                {#each settingsDias as span (span.from)}
                  <span class="block">
                    {localAt(span.fromDate, span.fromTime)} to {localAt(span.toDate, span.toTime)}: {@render spanDia(
                      span
                    )}
                  </span>
                {/each}
              {/if}
            </span>
          {/if}
          {#if action.deviceIob}
            <span class="block" data-testid="loop-analysis-dia-device">
              {#if action.calculatedIob}
                Some insulin on board in this range comes from your loop. Your loop uses its own DIA
                for it.
              {:else}
                All insulin on board in this range comes from your loop. Your loop uses its own DIA
                for it.
              {/if}
            </span>
          {/if}
        </span>
      </li>
    {/if}
  </ul>
{/if}
