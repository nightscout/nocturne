<script lang="ts">
  import { resolve } from "$app/paths";
  import { page } from "$app/state";
  import type {
    HistoryStretch,
    UnansweredDays,
    UnreadableBasalProgram,
  } from "@nocturne/api-client";
  import { canOpenReport, reportViewer } from "#lib/navigation/report-navigation.svelte.js";
  import { formatMediumDate, formatMediumDateRange } from "#lib/utils/formatting.js";
  import { plural } from "#lib/utils/plural.js";

  interface Props {
    /** Records left out because the user had deleted them. */
    deleted?: number;
    /** Records of a kind Nocturne does not store. */
    unsupported?: number;
    /** Doses with no insulin and no carbs. */
    emptyDoses?: number;
    /**
     * Doses an import left out because the source holds the amount in a form Nocturne does not
     * read.
     */
    dosesNotTaken?: number;
    /** Records an import left out because they carry no time of their own. */
    undated?: number;
    /** Records with a value Nocturne could not store, kept as rejected uploads. */
    refused?: number;
    /** Records the source holds in a form Nocturne could not read. */
    unreadable?: number;
    /**
     * Doses a sync did not add or update because the source holds the amount or the time in a form
     * Nocturne does not read.
     */
    dosesUnreadable?: number;
    /** Carb entries left out because only the graph of the source has them. */
    carbsLeftOut?: number;
    /** Foods with no ID that a sync could not tell apart from a stored food. */
    foodsNotToldApart?: number;
    /** Carbs a sync did not add because the source holds them in exchanges. */
    carbsInExchanges?: number;
    /** Basal programs left out because Nocturne could not read a rate in them. */
    unreadableBasalPrograms?: UnreadableBasalProgram[];
    /** Days the source did not answer for. */
    unansweredDays?: UnansweredDays[];
    /** Records not added because a record from another source uses their ID. */
    heldByAnotherSource?: number;
    /** History a sync left out that the next scheduled syncs read. */
    historyToCome?: HistoryStretch;
    class?: string;
  }

  const {
    deleted = 0,
    unsupported = 0,
    emptyDoses = 0,
    dosesNotTaken = 0,
    undated = 0,
    refused = 0,
    unreadable = 0,
    dosesUnreadable = 0,
    carbsLeftOut = 0,
    foodsNotToldApart = 0,
    carbsInExchanges = 0,
    unreadableBasalPrograms = [],
    unansweredDays = [],
    heldByAnotherSource = 0,
    historyToCome,
    class: className = "",
  }: Props = $props();

  const listed = $derived(
    canOpenReport("/reports/data-quality/rejected-uploads", reportViewer(page.data))
  );

  /** The start of the day in the browser's zone, which is the zone it is written in. */
  const startOf = (day: string) => new Date(`${day}T00:00:00`);
</script>

{#if historyToCome?.to}
  <p class={className}>
    {#if historyToCome.from}
      In the next syncs, Nocturne gets the records from this time:
      {formatMediumDateRange(new Date(historyToCome.from), new Date(historyToCome.to))}.
    {:else}
      In the next syncs, Nocturne gets the records from before {formatMediumDate(historyToCome.to)}.
    {/if}
  </p>
{/if}
{#if deleted > 0}
  <p class={className}>
    {plural(deleted, [
      "# record was not added again because you had deleted it.",
      "# records were not added again because you had deleted them.",
    ])}
  </p>
{/if}
{#if unsupported > 0}
  <p class={className}>
    {plural(unsupported, [
      "# record was not added because Nocturne does not store that kind of record.",
      "# records were not added because Nocturne does not store that kind of record.",
    ])}
  </p>
{/if}
{#if emptyDoses > 0}
  <p class={className}>
    {plural(emptyDoses, [
      "# dose was not added because it has no insulin and no carbs.",
      "# doses were not added because they have no insulin and no carbs.",
    ])}
  </p>
{/if}
{#if dosesNotTaken > 0}
  <p class={className}>
    {plural(dosesNotTaken, [
      "# dose was left out because Nocturne could not read the amount from Nightscout.",
      "# doses were left out because Nocturne could not read the amounts from Nightscout.",
    ])}
  </p>
{/if}
{#if undated > 0}
  <p class={className}>
    {plural(undated, [
      "# record was not added because it has no date or time.",
      "# records were not added because they have no date or time.",
    ])}
  </p>
{/if}
{#if unreadable > 0}
  <p class={className}>
    {plural(unreadable, [
      "# record was not added because Nocturne could not read it. A copy from an earlier sync stays.",
      "# records were not added because Nocturne could not read them. Copies from earlier syncs stay.",
    ])}
  </p>
{/if}
{#if dosesUnreadable > 0}
  <p class={className}>
    {plural(dosesUnreadable, [
      "# dose was not added or updated because Nocturne could not read the amount or the time. If Nocturne already has an amount for it, that amount does not change.",
      "# doses were not added or updated because Nocturne could not read the amounts or the times. If Nocturne already has an amount for a dose, that amount does not change.",
    ])}
  </p>
{/if}
{#if carbsLeftOut > 0}
  <p class={className}>
    {plural(carbsLeftOut, [
      "# carb entry was not added because only the graph of the source shows it. It can be the same carbs as a meal or a bolus.",
      "# carb entries were not added because only the graph of the source shows them. They can be the same carbs as a meal or a bolus.",
    ])}
  </p>
{/if}
{#if foodsNotToldApart > 0}
  <p class={className}>
    {plural(foodsNotToldApart, [
      "# food was not added because Nocturne cannot tell it apart from a food with the same time and carbs.",
      "# foods were not added because Nocturne cannot tell them apart from foods with the same time and carbs.",
    ])}
  </p>
{/if}
{#each unansweredDays as days (days.from)}
  {#if days.from && days.through}
    <p class={className}>
      The source did not send the data for
      {formatMediumDateRange(startOf(days.from), startOf(days.through))}. Records can be missing on
      these days.
    </p>
  {/if}
{/each}
{#if carbsInExchanges > 0}
  <p class={className}>
    {plural(carbsInExchanges, [
      "The carbs of # bolus were not added because they are in exchanges. Nocturne reads carbs in grams only.",
      "The carbs of # boluses were not added because they are in exchanges. Nocturne reads carbs in grams only.",
    ])}
  </p>
{/if}
{#each unreadableBasalPrograms as program, i (i)}
  <p class={className}>
    {#if program.isActive && program.keepsEarlierVersion}
      Nocturne could not read a rate in the active basal program "{program.name}" and did not update
      it. The last version that Nocturne could read stays in use, and the pump possibly runs other
      rates.
    {:else if program.isActive}
      Nocturne could not read a rate in the active basal program "{program.name}" and has no earlier
      version of it. There is no basal rate for this program.
    {:else if program.keepsEarlierVersion}
      Nocturne could not read a rate in the basal program "{program.name}" and did not update it.
      The last version that Nocturne could read stays in use.
    {:else}
      Nocturne could not read a rate in the basal program "{program.name}" and has no earlier
      version of it. There is no basal rate for this program.
    {/if}
  </p>
{/each}
{#if heldByAnotherSource > 0}
  <p class={className}>
    {plural(heldByAnotherSource, [
      "# record was not added because a record from another source has the same ID. Nocturne keeps the record from the other source.",
      "# records were not added because records from another source have the same IDs. Nocturne keeps the records from the other source.",
    ])}
  </p>
{/if}
{#if refused > 0 && !listed}
  <p class={className}>
    {plural(refused, ["# record could not be stored.", "# records could not be stored."])}
  </p>
{:else if refused > 0}
  <p class={className}>
    {plural(refused, [
      "# record could not be stored. It is listed under",
      "# records could not be stored. They are listed under",
    ])}

    <a href={resolve("reports/data-quality/rejected-uploads")} class="underline">
      Rejected uploads
    </a>

    .
  </p>
{/if}
