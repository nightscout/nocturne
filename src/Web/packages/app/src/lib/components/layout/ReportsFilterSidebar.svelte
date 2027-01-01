<script lang="ts">
  import * as Sheet from "#lib/components/ui/sheet/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import { Separator } from "#lib/components/ui/separator/index.js";
  import { ScrollArea } from "#lib/components/ui/scroll-area/index.js";
  import { untrack } from "svelte";
  import { goto } from "$app/navigation";
  import { shownAddress } from "#lib/navigation/shown-address.js";
  import { getLocalTimeZone, parseDate } from "@internationalized/date";
  import type { DateRange } from "bits-ui";
  import {
    requireDateParamsContext,
    withRange,
    type RangeWrite,
  } from "#lib/hooks/date-params.svelte.js";
  import { reportToday } from "#lib/reports/report-day.js";
  import { getReportSlots } from "#lib/hooks/report-slots.svelte.js";
  import { RangeCalendar } from "#lib/components/ui/range-calendar/index.js";
  import { dayCount, exceedsDaySpan, outsideDaySpan } from "#lib/utils/date-range.js";
  import { getV4ApiLimits } from "#lib/api/generated/metadatas.generated.remote.js";
  import { formatLocale, formatMediumDateRange } from "#lib/utils/formatting.js";
  import Calendar from "@lucide/svelte/icons/calendar";
  import Filter from "@lucide/svelte/icons/funnel";
  import RotateCcw from "@lucide/svelte/icons/rotate-ccw";
  import type { ReadonlyURLSearchParams } from "$app/state";

  interface Props {
    open?: boolean;
    onOpenChange?: (open: boolean) => void;
  }

  let { open = $bindable(false), onOpenChange }: Props = $props();

  // Get shared date params from context (set by reports layout)
  const params = requireDateParamsContext();
  const slots = getReportSlots();
  const extension = $derived(slots?.filters ?? null);

  // Quick day presets
  const dayPresets = [
    { label: "Today", days: 1 },
    // @wc-include
    { label: "3 Days", days: 3 },
    // @wc-include
    { label: "7 Days", days: 7 },
    // @wc-include
    { label: "14 Days", days: 14 },
    // @wc-include
    { label: "30 Days", days: 30 },
    // @wc-include
    { label: "90 Days", days: 90 },
  ];

  const limits = getV4ApiLimits();
  const maxDays = $derived(limits.current?.maxDateSpanDays);

  // === DRAFT STATE ===
  // The pending date range selection before clicking "Apply filters".
  // This is the single source of truth; the highlighted preset is derived from it.
  let draftCalendarValue = $state<DateRange | undefined>(undefined);

  // Initialize draft state when the sidebar opens, from the resolved range
  // rather than the URL-only params: a default range seeded during hydration
  // never reaches the URL, so params.from/days can read as null while the range
  // on screen is intact.
  // Only opening seeds the drafts: a range that changes while the panel is open leaves them be.
  $effect(() => {
    if (!open) return;

    untrack(() => {
      extension?.begin();
      draftCalendarValue = {
        start: parseDate(params.fromDay),
        end: parseDate(params.toDay),
      };
    });
  });

  // The quick-selection preset to highlight: the whole-day span of the draft
  // range when it ends today and matches a preset, otherwise none. Derived from
  // the range itself so it stays correct whether set via preset or calendar.
  const selectedDays = $derived.by(() => {
    const start = draftCalendarValue?.start;
    const end = draftCalendarValue?.end;
    if (!start || !end) return undefined;

    if (end.toString() !== reportToday()) return undefined;

    const days = dayCount(start.toString(), end.toString());
    return dayPresets.some((p) => p.days === days) ? days : undefined;
  });

  const pendingStart = $derived(
    draftCalendarValue?.start && !draftCalendarValue.end ? draftCalendarValue.start : undefined
  );
  const isDateDisabled = $derived(outsideDaySpan(pendingStart, maxDays));
  const draftTooLong = $derived(
    !!draftCalendarValue?.start &&
      !!draftCalendarValue.end &&
      exceedsDaySpan(
        draftCalendarValue.start.toString(),
        draftCalendarValue.end.toString(),
        maxDays
      )
  );

  function selectPreset(daysCount: number) {
    const endDate = parseDate(reportToday());
    draftCalendarValue = {
      start: endDate.subtract({ days: daysCount - 1 }),
      end: endDate,
    };
  }

  function handleCalendarChange(newValue: DateRange | undefined) {
    if (newValue?.start && newValue?.end) {
      draftCalendarValue = newValue;
    }
  }

  /** Writes the range and the report's filters in one navigation, so one history entry. */
  async function write(
    range: RangeWrite | null,
    report: (search: ReadonlyURLSearchParams) => URLSearchParams
  ) {
    const shown = shownAddress().searchParams;
    const search = report(range ? withRange(shown, range) : shown);
    // eslint-disable-next-line svelte/no-navigation-without-resolve -- a query on the page on screen
    await goto(`?${search.toString()}`, { reset: false });
  }

  /**
   * Returns to the on-screen report's own default window and hands the range back to default mode,
   * so navigating to another report can adjust it again.
   */
  async function resetFilters() {
    open = false;
    onOpenChange?.(false);
    if (extension) await write(params.resetWrite(), extension.reset);
    else params.reset();
  }

  async function applyFilters() {
    const start = draftCalendarValue?.start;
    const end = draftCalendarValue?.end;

    open = false;
    onOpenChange?.(false);

    // A range matching a "last N days" preset commits as a relative range so it
    // stays anchored to today; anything else commits as an explicit custom range.
    if (extension) {
      const range =
        start && end
          ? selectedDays !== undefined
            ? params.dayRangeWrite(selectedDays)
            : params.customRangeWrite(start.toString(), end.toString())
          : null;
      await write(range, extension.apply);
    } else if (start && end) {
      if (selectedDays !== undefined) {
        params.setDayRange(selectedDays);
      } else {
        params.setCustomRange(start.toString(), end.toString());
      }
    }
  }

  const dateRangeText = $derived.by(() => {
    if (draftCalendarValue?.start && draftCalendarValue?.end) {
      return formatMediumDateRange(
        draftCalendarValue.start.toDate(getLocalTimeZone()),
        draftCalendarValue.end.toDate(getLocalTimeZone())
      );
    }
    return "Select dates";
  });
</script>

<Sheet.Root bind:open {onOpenChange}>
  <Sheet.Content side="right" class="w-[320px] sm:w-[400px]">
    <Sheet.Header class="px-6 py-4 border-b">
      <div class="flex items-center justify-between">
        <Sheet.Title class="flex items-center gap-2">
          <Filter class="h-5 w-5" />
          Report filters
        </Sheet.Title>
      </div>
      <Sheet.Description>
        {#if extension}
          Set the date range and the filters for this report.
        {:else}
          Adjust the date range for your report.
        {/if}
      </Sheet.Description>
    </Sheet.Header>

    <ScrollArea class="h-[calc(100dvh-180px)]">
      <div class="px-6 py-4 space-y-6">
        <!-- Quick Date Presets -->
        <div class="space-y-3">
          <Label>Quick selection</Label>
          <div class="grid grid-cols-3 gap-2">
            {#each dayPresets as preset (preset.days)}
              <Button
                variant={selectedDays === preset.days ? "default" : "outline"}
                aria-pressed={selectedDays === preset.days}
                size="xs"
                onclick={() => selectPreset(preset.days)}
              >
                {preset.label}
              </Button>
            {/each}
          </div>
        </div>

        <Separator />

        <!-- Calendar Selection -->
        <div class="space-y-3">
          <Label class="flex items-center">
            <Calendar class="h-4 w-4" />
            Custom date range
          </Label>
          <div class="text-sm text-muted-foreground mb-2">
            {dateRangeText}
          </div>
          <div class="border border-border rounded-lg overflow-hidden">
            <RangeCalendar
              bind:value={draftCalendarValue}
              captionLayout="dropdown"
              locale={formatLocale()}
              today={parseDate(reportToday())}
              onValueChange={handleCalendarChange}
              {isDateDisabled}
              {maxDays}
            />
          </div>
          {#if draftTooLong}
            <p class="text-sm text-destructive" role="alert">
              The date range must not be longer than {maxDays} days.
            </p>
          {/if}
        </div>

        {#if extension}
          <Separator />
          {@render extension.fields()}
        {/if}
      </div>
    </ScrollArea>

    <div class="absolute bottom-0 left-0 right-0 p-4 border-t border-border bg-background">
      <div class="flex gap-2">
        <Button variant="outline" class="flex-1" onclick={resetFilters}>
          <RotateCcw class="h-4 w-4 mr-2" />
          Reset
        </Button>
        <Button class="flex-1" disabled={draftTooLong} onclick={applyFilters}>Apply filters</Button>
      </div>
    </div>
  </Sheet.Content>
</Sheet.Root>
