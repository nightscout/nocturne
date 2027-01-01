<script lang="ts">
  import BasalScheduleNote from "#lib/components/reports/BasalScheduleNote.svelte";
  import SensorRangeNote from "#lib/components/reports/SensorRangeNote.svelte";
  import { cn } from "#lib/utils/index.js";
  import type { AlertLevel } from "#lib/utils/severity-style.js";
  import * as Tooltip from "#lib/components/ui/tooltip/index.js";
  import * as Popover from "#lib/components/ui/popover/index.js";
  import { TrackerCategoryIcon } from "#lib/components/icons/index.js";
  import DayStackedBar from "#lib/components/calendar/DayStackedBar.svelte";
  import { sparklineEntries } from "#lib/components/calendar/sparkline-entry.js";
  import DayGlucoseProfile from "#lib/components/calendar/DayGlucoseProfile.svelte";
  import ChartSummary from "#lib/components/charts/ChartSummary.svelte";
  import EyeOff from "@lucide/svelte/icons/eye-off";
  import TrackerPopoverContent from "#lib/components/calendar/TrackerPopoverContent.svelte";
  import { TrackerCategory } from "#lib/api/index.js";
  import type { TrackerInstanceDto, TrackerDefinitionDto, PunchCardDay } from "#lib/api/index.js";
  import { dayTreatments, notAvailableText } from "#lib/utils/access-text.svelte.js";

  /** A calendar grid slot: a day with data, a numbered day without, or padding. */
  type CalendarSlot = PunchCardDay | null | { empty: true; dayNumber?: number };

  interface CalendarTrackerEvent {
    instance: TrackerInstanceDto;
    eventType: "start" | "due" | "completed";
    date: string;
  }
  import { formatLocale, bgText, onePlacePercent, wholePercent } from "#lib/utils/formatting.js";
  import type { DayReport } from "#lib/components/dashboard/glucose-chart/day-in-review.js";
  import type { GlucoseUnits } from "#lib/utils/formatting.js";
  import {
    formatCalendarDate,
    getCalendarDayNumber,
  } from "#lib/components/calendar/calendar-date.js";

  import { reportToday } from "#lib/reports/report-day.js";

  let {
    day,
    viewMode,
    showTirPercent,
    currentYear,
    currentMonth,
    trackerEvents,
    definitions,
    openPopoverId = $bindable(),
    units,
    unitLabel,
    glucoseCeiling,
    treatmentsWithheld = false,
    opens,
    handleDayClick,
    getDefinition,
    getTrackerLevel,
    getTrackerTone,
    formatTrackerStartTime,
    openCompletionDialog,
  }: {
    day: CalendarSlot;
    viewMode: "tir" | "profile";
    showTirPercent: boolean;
    currentYear: number;
    currentMonth: number;
    trackerEvents: Map<string, CalendarTrackerEvent[]>;
    definitions: TrackerDefinitionDto[];
    openPopoverId: string | null;
    units: GlucoseUnits;
    unitLabel: string;
    /** The glucose ceiling every cell of the month's glucose view shares. */
    glucoseCeiling?: number | null;
    /** The viewer's access leaves out the insulin and carbs. */
    treatmentsWithheld?: boolean;
    /** The report a click on the day opens. Without one the day is no button. */
    opens: DayReport["opens"] | undefined;
    handleDayClick: (day: PunchCardDay) => void;
    getDefinition: (
      instance: TrackerInstanceDto,
      defs: TrackerDefinitionDto[]
    ) => TrackerDefinitionDto | undefined;
    getTrackerLevel: (instance: TrackerInstanceDto) => AlertLevel;
    getTrackerTone: (eventType: string, level: AlertLevel) => string;
    formatTrackerStartTime: (startedAt: string | undefined) => string | null;
    openCompletionDialog: (
      instance: TrackerInstanceDto,
      def: TrackerDefinitionDto | undefined,
      date: string
    ) => void;
  } = $props();

  function getCellClasses(day: CalendarSlot): string {
    const base =
      "flex min-w-0 items-center justify-center rounded-md @md:rounded-lg border min-h-20 relative";
    const isTodayCell = day && "date" in day && day.date === reportToday();

    return cn(
      base,
      isTodayCell ? "bg-primary/5 border-primary today-mark" : "border-border/50 bg-background/50"
    );
  }

  const dateStr = $derived(
    day && "date" in day
      ? day.date
      : day && "dayNumber" in day
        ? `${currentYear}-${String(currentMonth + 1).padStart(2, "0")}-${String(day.dayNumber).padStart(2, "0")}`
        : null
  );

  const dayTrackerEvents = $derived(dateStr ? (trackerEvents.get(dateStr) ?? []) : []);

  /** A dated day's figures, defaulted once so the markup reads plain numbers. */
  const stats = $derived.by(() => {
    if (!day || !("date" in day) || day.date === undefined) return null;
    return {
      source: day,
      date: day.date,
      day:
        day.timestamp !== undefined && day.endTimestamp !== undefined
          ? { startMills: day.timestamp, endMills: day.endTimestamp }
          : undefined,
      totalReadings: day.totalReadings ?? 0,
      lowCoverage: day.isLowCoverage ?? false,
      coveragePercent: day.coveragePercent ?? 0,
      veryLowPercent: day.veryLowPercent ?? 0,
      lowPercent: day.lowPercent ?? 0,
      inRangePercent: day.inRangePercent ?? 0,
      highPercent: day.highPercent ?? 0,
      veryHighPercent: day.veryHighPercent ?? 0,
      totalCarbs: day.totalCarbs,
      totalInsulin: day.totalInsulin,
      totalBolus: day.totalBolus,
      totalBasal: day.totalBasal,
      basalScheduleMissingHours: day.basalScheduleMissingHours,
      basalScheduleWithheldHours: day.basalScheduleWithheldHours,
      averageGlucose: day.averageGlucose ?? 0,
      outsideSensorRange: day.outsideSensorRange,
      entries: sparklineEntries(day.entries),
    };
  });
  const lowCoverageText = (percent: number) =>
    `Not much data: the readings that statistics use cover ${wholePercent(Math.floor(percent))} of the day, so the figures for this day are less certain.`;
  const excludedText = $derived(
    "Statistics do not use the readings of this day. A person or the sensor marked them as not accurate."
  );

  const dateLabel = $derived(
    stats
      ? formatCalendarDate(stats.date, formatLocale(), {
          weekday: "long",
          month: "short",
          day: "numeric",
        })
      : ""
  );
</script>

{#snippet lowCoverageNote(percent: number)}
  <div class="text-xs text-muted-foreground" data-testid="low-coverage">
    {lowCoverageText(percent)}
  </div>
{/snippet}

{#snippet daySummary(figures: NonNullable<typeof stats>)}
  <ChartSummary
    text={`${dateLabel}: very high ${onePlacePercent(figures.veryHighPercent)}, high ${onePlacePercent(figures.highPercent)}, in range ${onePlacePercent(figures.inRangePercent)}, low ${onePlacePercent(figures.lowPercent)}, very low ${onePlacePercent(figures.veryLowPercent)} of readings. Average glucose ${bgText(figures.averageGlucose, units)} ${unitLabel}.${figures.lowCoverage ? ` ${lowCoverageText(figures.coveragePercent)}` : ""}`}
  />
{/snippet}

{#snippet openHint()}
  {#if opens}
    <div class="text-xs text-muted-foreground italic pt-1">
      {opens === "review"
        ? "Select to view full day report"
        : "Select to view the readings of this day"}
    </div>
  {/if}
{/snippet}

{#snippet excludedDay()}
  <EyeOff class="size-4 @md:size-5" aria-hidden="true" />
  <span class="sr-only">{dateLabel}</span>
  <span class="sr-only text-xs @md:not-sr-only">Not used</span>
  <span class="sr-only">{excludedText}</span>
{/snippet}

{#snippet dayNumber(value: number | string | undefined, strong: boolean)}
  <span
    class={cn(
      "absolute top-1 left-1 @md:left-2 text-xs text-muted-foreground z-10",
      strong && "font-medium"
    )}
  >
    {value}
  </span>
{/snippet}

{#snippet trackerIcons()}
  {#if dayTrackerEvents.length > 0}
    <div
      class="absolute right-0.5 bottom-0.5 @md:right-1 @md:bottom-auto @md:top-1 flex gap-0.5 z-10"
    >
      {#each dayTrackerEvents as event (`${event.instance.id}-${event.eventType}`)}
        {@const def = getDefinition(event.instance, definitions)}
        {@const level = event.eventType === "due" ? getTrackerLevel(event.instance) : "none"}
        {@const category = def?.category ?? TrackerCategory.Consumable}
        {@const startTime = formatTrackerStartTime(event.instance.startedAt)}
        {@const popoverId = `${event.instance.id}-${event.eventType}-${event.date}`}
        <Popover.Root
          open={openPopoverId === popoverId}
          onOpenChange={(open) => (openPopoverId = open ? popoverId : null)}
        >
          <Popover.Trigger>
            {#snippet child({ props }: { props: Record<string, unknown> })}
              <!-- eslint-disable-next-line no-restricted-syntax -- tracker dot is a popover trigger inside a calendar cell -->
              <button
                {...props}
                class="size-3.5 @md:size-4 rounded-full flex items-center justify-center hover:scale-125 transition-transform {getTrackerTone(
                  event.eventType,
                  level
                )}"
                title={event.instance.definitionName}
              >
                <TrackerCategoryIcon {category} class="size-2.5 @md:size-3" />
              </button>
            {/snippet}
          </Popover.Trigger>
          <Popover.Content class="w-64 p-3" side="top">
            <TrackerPopoverContent
              {event}
              {category}
              {startTime}
              {level}
              {openCompletionDialog}
              {def}
            />
          </Popover.Content>
        </Popover.Root>
      {/each}
    </div>
  {/if}
{/snippet}

<div class={getCellClasses(day)}>
  {#if stats && stats.totalReadings > 0}
    {@render dayNumber(getCalendarDayNumber(stats.date), true)}
    {@render daySummary(stats)}
    {@render trackerIcons()}

    <!-- Show chart based on view mode -->
    <Tooltip.Root>
      <Tooltip.Trigger>
        {#snippet child({ props }: { props: Record<string, unknown> })}
          {#if viewMode === "tir"}
            <div
              {...props}
              class={cn(
                "absolute inset-0 p-1 pt-5 @md:p-2 @md:pt-6",
                dayTrackerEvents.length > 0 && "@max-md:pb-5"
              )}
            >
              <!-- Only the bar washes out: the in-range figure over it keeps its contrast. -->
              <div
                class={cn("h-full w-full", stats.lowCoverage && "opacity-40 saturate-50")}
                data-low-coverage={stats.lowCoverage || undefined}
              >
                <DayStackedBar
                  veryLowPercent={stats.veryLowPercent}
                  lowPercent={stats.lowPercent}
                  inRangePercent={stats.inRangePercent}
                  highPercent={stats.highPercent}
                  veryHighPercent={stats.veryHighPercent}
                  date={dateLabel}
                  onclick={opens && (() => handleDayClick(stats.source))}
                />
              </div>
              {#if showTirPercent}
                <span
                  data-testid="tir-percent"
                  class="pointer-events-none absolute inset-x-0 top-1/2 mx-auto w-fit -translate-y-1/2 rounded bg-background/80 px-1 text-xs font-semibold text-foreground tabular-nums"
                >
                  {wholePercent(stats.inRangePercent)}
                </span>
              {/if}
            </div>
          {:else}
            <div
              {...props}
              class={cn("absolute inset-0", stats.lowCoverage && "opacity-40 saturate-50")}
              data-low-coverage={stats.lowCoverage || undefined}
            >
              <DayGlucoseProfile
                entries={stats.entries}
                day={stats.day}
                date={dateLabel}
                ceiling={glucoseCeiling}
                onclick={opens && (() => handleDayClick(stats.source))}
              />
            </div>
          {/if}
        {/snippet}
      </Tooltip.Trigger>
      <Tooltip.Content variant="popover" side="top">
        <div class="space-y-1.5">
          <div class="font-medium text-sm">
            {dateLabel}
          </div>
          {#if stats.lowCoverage}
            {@render lowCoverageNote(stats.coveragePercent)}
          {/if}
          <div class="grid grid-cols-2 gap-x-4 gap-y-1 text-xs">
            <div class="flex items-center gap-1.5">
              <span class="w-2 h-2 rounded-full bg-glucose-very-high color-key"></span>
              <span class="text-muted-foreground">Very high:</span>
            </div>
            <span class="font-medium">{onePlacePercent(stats.veryHighPercent)}</span>
            <div class="flex items-center gap-1.5">
              <span class="w-2 h-2 rounded-full bg-glucose-high color-key"></span>
              <span class="text-muted-foreground">High:</span>
            </div>
            <span class="font-medium">{onePlacePercent(stats.highPercent)}</span>
            <div class="flex items-center gap-1.5">
              <span class="w-2 h-2 rounded-full bg-glucose-in-range color-key"></span>
              <span class="text-muted-foreground">In range:</span>
            </div>
            <span class="font-medium">{onePlacePercent(stats.inRangePercent)}</span>
            <div class="flex items-center gap-1.5">
              <span class="w-2 h-2 rounded-full bg-glucose-low color-key"></span>
              <span class="text-muted-foreground">Low:</span>
            </div>
            <span class="font-medium">{onePlacePercent(stats.lowPercent)}</span>
            <div class="flex items-center gap-1.5">
              <span class="w-2 h-2 rounded-full bg-glucose-very-low color-key"></span>
              <span class="text-muted-foreground">Very low:</span>
            </div>
            <span class="font-medium">{onePlacePercent(stats.veryLowPercent)}</span>
          </div>
          <div class="border-t pt-1.5 mt-1.5 grid grid-cols-2 gap-x-4 gap-y-1 text-xs">
            {#if treatmentsWithheld}
              <span class="col-span-2 text-muted-foreground">
                {notAvailableText(dayTreatments())}
              </span>
            {:else if stats.totalInsulin == null}
              <span class="col-span-2 text-muted-foreground">
                No insulin and no carbs were recorded on this day.
              </span>
            {:else}
              <span class="text-muted-foreground">Carbs:</span>
              <span class="font-medium">{(stats.totalCarbs ?? 0).toFixed(0)}g</span>
              <span class="text-muted-foreground">Bolus:</span>
              <span class="font-medium">{(stats.totalBolus ?? 0).toFixed(1)}U</span>
              <span class="text-muted-foreground">Basal:</span>
              <span class="font-medium">{(stats.totalBasal ?? 0).toFixed(1)}U</span>
            {/if}
            <span class="text-muted-foreground">Avg glucose:</span>
            <span class="font-medium">
              {bgText(stats.averageGlucose, units)}
              {unitLabel}
            </span>
          </div>
          <BasalScheduleNote
            hours={stats.basalScheduleMissingHours}
            withheldHours={stats.basalScheduleWithheldHours}
          />
          <SensorRangeNote share={stats.outsideSensorRange} />
          {@render openHint()}
        </div>
      </Tooltip.Content>
    </Tooltip.Root>
  {:else if day && "empty" in day}
    {@render dayNumber(day.dayNumber, false)}
    {@render trackerIcons()}
    <div
      class="size-4 @md:size-6 rounded-full border-2 border-dashed border-muted-foreground/20"
    ></div>
  {:else if stats?.source.hasOnlyExcludedReadings}
    {@render dayNumber(getCalendarDayNumber(stats.date), true)}
    {@render trackerIcons()}
    <Tooltip.Root>
      <Tooltip.Trigger>
        {#snippet child({ props }: { props: Record<string, unknown> })}
          {@const cell = {
            ...props,
            class: cn(
              "absolute inset-0 flex flex-col items-center justify-center gap-1 pt-4 text-muted-foreground",
              dayTrackerEvents.length > 0 && "@max-md:pb-5"
            ),
            "data-testid": "excluded-day",
          }}
          {#if opens}
            <!-- eslint-disable-next-line no-restricted-syntax -- the whole calendar cell is the target -->
            <button {...cell} type="button" onclick={() => handleDayClick(stats.source)}>
              {@render excludedDay()}
            </button>
          {:else}
            <div {...cell}>{@render excludedDay()}</div>
          {/if}
        {/snippet}
      </Tooltip.Trigger>
      <Tooltip.Content variant="popover" side="top">
        <div class="space-y-1.5">
          <div class="font-medium text-sm">{dateLabel}</div>
          <div class="max-w-xs text-xs text-muted-foreground">{excludedText}</div>
          {@render openHint()}
        </div>
      </Tooltip.Content>
    </Tooltip.Root>
  {:else if stats}
    {@render dayNumber(getCalendarDayNumber(stats.date), false)}
    {@render trackerIcons()}
    <div
      class="size-4 @md:size-6 rounded-full border-2 border-dashed border-muted-foreground/20"
    ></div>
  {:else}
    <!-- Empty cell (before/after month) -->
  {/if}
</div>
