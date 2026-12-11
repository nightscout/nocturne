<!--
  Identifies a printed report: whose data, which period, when it was printed.
  The first page carries it in full; every page carries a one-line summary and
  page number in the `@page` footer, so a loose sheet can still be placed.
-->
<script lang="ts">
  import { daysText } from "#lib/utils/count-phrases.svelte.js";
  import { onMount } from "svelte";
  import { getReportSubject } from "#lib/api/reports.remote.js";
  import { formatCalendarDate } from "#lib/components/calendar/calendar-date.js";
  import {
    formatLocale,
    formatMediumDateRange,
    formatMediumDateTime,
  } from "#lib/utils/formatting.js";
  import { dayCount, endOfDay, startOfDay } from "#lib/utils/date-range.js";
  import { cssString } from "./css-string";
  import type { ReportPrintMeta } from "./report-print.svelte";

  interface Props {
    title: string;
    period: ReportPrintMeta["period"];
  }

  let { title, period }: Props = $props();

  const subject = getReportSubject();
  const name = $derived(subject.current?.name ?? null);
  const dateOfBirth = $derived.by(() => {
    const dob = subject.current?.dateOfBirth;
    if (!dob) return null;
    return formatCalendarDate(dob.slice(0, 10), formatLocale(), {
      year: "numeric",
      month: "short",
      day: "numeric",
    });
  });

  const periodText = $derived.by(() => {
    if (!period) return null;
    if ("label" in period) return period.label;
    const days = dayCount(period.from, period.to);
    const range = formatMediumDateRange(startOfDay(period.from), endOfDay(period.to));
    // eslint-disable-next-line count/no-count-guard -- a one-day range names no length
    return days === 1 ? range : `${range} (${daysText(days)})`;
  });

  let printedAt = $state(new Date());
  /**
   * The footer names the subject, which the server renders before its query resolves, so the rules
   * are written only in the browser, where they are printed: written on the server they differ on
   * hydration.
   */
  let hydrated = $state(false);
  onMount(() => {
    hydrated = true;
  });
  $effect(() => {
    const stamp = () => (printedAt = new Date());
    window.addEventListener("beforeprint", stamp);
    return () => window.removeEventListener("beforeprint", stamp);
  });

  const footer = $derived(
    [name, title, periodText].filter((part): part is string => !!part).join("  ·  ")
  );
  const pageRules = $derived(
    `<style>@media print { @page { ` +
      `@bottom-left { content: ${cssString(footer)}; font: 7.5pt Montserrat, sans-serif; color: #444; } ` +
      `@bottom-right { content: counter(page) " / " counter(pages); font: 7.5pt Montserrat, sans-serif; color: #444; } ` +
      `} }</style>`
  );
</script>

<svelte:head>
  <!-- eslint-disable-next-line svelte/no-at-html-tags -- every interpolated value passes through cssString -->
  {#if hydrated}{@html pageRules}{/if}
</svelte:head>

{#snippet writeIn()}
  <span class="inline-block w-48 border-b border-foreground/60">&nbsp;</span>
{/snippet}

<header class="mb-4 hidden px-3 print:block">
  <div class="flex items-baseline justify-between gap-4 border-b-2 border-foreground pb-1">
    <p class="text-lg font-bold text-foreground">{title}</p>
    <span class="text-xs font-medium text-muted-foreground">Nocturne</span>
  </div>
  <dl class="mt-2 grid grid-cols-[auto_1fr_auto_1fr] items-baseline gap-x-3 gap-y-1 text-xs">
    <dt class="text-muted-foreground">Patient</dt>
    <dd class="font-semibold text-foreground">
      {#if name}{name}{:else}{@render writeIn()}{/if}
    </dd>
    <dt class="text-muted-foreground">Date of birth</dt>
    <dd class="text-foreground">
      {#if dateOfBirth}{dateOfBirth}{:else}{@render writeIn()}{/if}
    </dd>
    {#if periodText}
      <dt class="text-muted-foreground">Period</dt>
      <dd class="text-foreground">{periodText}</dd>
    {/if}
    <dt class="text-muted-foreground">Printed</dt>
    <dd class="text-foreground">{formatMediumDateTime(printedAt)}</dd>
  </dl>
</header>
