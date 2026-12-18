<script lang="ts">
  /**
   * Per-week rollup rows for the trends page, most recent week first. Each tracked night is a
   * weekday-keyed link to its single-night report.
   */
  import { resolve } from "$app/paths";
  import type { SleepNightSummary, SleepWeekSummary } from "#lib/api/index.js";
  import { formatMinutesDuration } from "#lib/utils/duration.svelte.js";
  import {
    parseCalendarDate,
    weekdayIndex,
    weekdayLabels,
  } from "#lib/components/calendar/calendar-date.js";
  import { formatLocale, typedPercent } from "#lib/utils/formatting.js";
  import { plural } from "#lib/utils/plural.js";

  interface Props {
    weeks: SleepWeekSummary[];
    /** Flat night list from the same report, used to place each week's sessions on weekdays. */
    nights: SleepNightSummary[];
  }

  let { weeks, nights }: Props = $props();

  const nightsBySessionId = $derived(
    new Map(nights.filter((n) => n.sessionId).map((n) => [n.sessionId!, n]))
  );

  interface WeekdayCell {
    initial: string;
    /** Display-night date (YYYY-MM-DD) — the drill-down route key. */
    date?: string;
    title?: string;
  }

  interface WeekRow {
    week: SleepWeekSummary;
    cells: WeekdayCell[];
  }

  // Most recent week first; weekday cells linking where a night exists.
  const rows = $derived.by<WeekRow[]>(() =>
    weeks
      .map((week) => {
        const firstDay = parseCalendarDate((week.weekStart ?? "").slice(0, 10)).getDay();
        const cells: WeekdayCell[] = weekdayLabels(
          formatLocale(),
          "narrow",
          undefined,
          firstDay
        ).map((initial) => ({ initial }));
        for (const id of week.sessionIds ?? []) {
          const night = nightsBySessionId.get(id);
          if (!night?.displayDate) continue;
          const dateStr = night.displayDate;
          const idx = weekdayIndex(parseCalendarDate(dateStr), firstDay);
          // First night wins on a shared display day — same tie-break as the
          // composition chart's day mapping.
          if (cells[idx].date) continue;
          cells[idx].date = dateStr;
          cells[idx].title = `${night.date} · ${formatMinutesDuration(night.sleepMinutes ?? 0)}`;
        }
        return { week, cells };
      })
      .reverse()
  );

  function statsParts(week: SleepWeekSummary): string[] {
    const nights = plural(week.daysInRange ?? 0, ["# night", "# nights"]);
    const average = formatMinutesDuration(week.meanAsleepMinutes ?? 0);
    const tracked = (week.nightCount ?? 0).toLocaleString(formatLocale());
    // @wc-include
    const parts: string[] = [`${tracked} of ${nights}`, `avg ${average}`];
    if (week.meanScore != null) {
      const score = Math.round(week.meanScore);
      // @wc-include
      parts.push(`score ${score}`);
    }
    if (week.meanTirPct != null) {
      const tir = Math.round(week.meanTirPct);
      // @wc-include
      parts.push(`TIR ${typedPercent(tir)}`);
      parts.push(plural(week.totalHypoCount ?? 0, ["# low", "# lows"]));
    }
    return parts;
  }
</script>

<div class="divide-y divide-border/60">
  {#each rows as { week, cells } (week.weekStart)}
    <div class="flex flex-wrap items-center gap-x-4 gap-y-1.5 py-2.5 first:pt-0 last:pb-0">
      <div class="min-w-0 flex-1 basis-48">
        <div class="text-sm font-medium">{week.label}</div>
        {#if (week.nightCount ?? 0) > 0}
          <div class="text-xs text-muted-foreground">
            {statsParts(week).join(" · ")}
          </div>
        {:else}
          <div class="text-xs text-muted-foreground">No nights tracked</div>
        {/if}
      </div>
      <div class="flex items-center gap-1" aria-label="Nights in {week.label}">
        {#each cells as cell, i (i)}
          {#if cell.date}
            <a
              href={resolve("/(authenticated)/reports/sleep/[date]", { date: cell.date })}
              title={cell.title}
              class="flex size-6 items-center justify-center rounded-md bg-report-lifestyle/15 text-xs font-medium text-foreground transition-colors hover:bg-report-lifestyle/30 print:bg-transparent print:font-bold"
            >
              {cell.initial}
            </a>
          {:else}
            <!-- On paper a night without data prints as a dash: a paler letter is lost in black and white. -->
            <span
              class="flex size-6 items-center justify-center rounded-md text-xs text-muted-foreground/40 print:text-foreground"
            >
              <span class="print:hidden">{cell.initial}</span>
              <span class="hidden print:inline" aria-hidden="true">–</span>
            </span>
          {/if}
        {/each}
      </div>
    </div>
  {/each}
</div>
