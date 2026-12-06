<script lang="ts">
  import { daysText } from "#lib/utils/count-phrases.svelte.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { getLocalTimeZone, parseDate, today } from "@internationalized/date";
  import type { DateRange } from "bits-ui";
  import { queryParameters } from "sveltekit-search-params";

  import { RangeCalendar } from "#lib/components/ui/range-calendar/index.js";
  import { formatLocale, formatMediumDateRange } from "#lib/utils/formatting.js";
  import { exceedsDaySpan, outsideDaySpan } from "#lib/utils/date-range.js";
  import { getV4ApiLimits } from "#lib/api/generated/metadatas.generated.remote.js";
  import * as Popover from "#lib/components/ui/popover/index.js";
  import * as ToggleGroup from "#lib/components/ui/toggle-group/index.js";
  import ChevronDownIcon from "@lucide/svelte/icons/chevron-down";

  interface Props {
    showDaysPresets?: boolean;
    defaultDays?: number;
    onDateChange?: (params: {
      from?: string;
      to?: string;
      days?: number;
    }) => void;
  }

  let {
    showDaysPresets = true,
    defaultDays = 7,
    onDateChange,
  }: Props = $props();

  // URL search params using sveltekit-search-params
  const params = queryParameters({
    days: {
      encode: (value: number | undefined) => value?.toString() ?? "",
      decode: (value: string | null) => {
        if (!value) return undefined;
        const parsed = parseInt(value);
        return isNaN(parsed) ? undefined : parsed;
      },
      defaultValue: undefined,
    },
    from: {
      encode: (value: string | undefined) => value ?? "",
      decode: (value: string | null) => value || undefined,
      defaultValue: undefined,
    },
    to: {
      encode: (value: string | undefined) => value ?? "",
      decode: (value: string | null) => value || undefined,
      defaultValue: undefined,
    },
  });

  const limits = getV4ApiLimits();
  const maxDays = $derived(limits.current?.maxDateSpanDays);

  let value = $state<DateRange | undefined>();
  let open = $state(false);
  let initialized = $state(false);

  // Derived state for selected days (for UI highlighting)
  const selectedDays = $derived(params.days);

  // Initialize and sync state with URL parameters
  $effect(() => {
    if (!initialized) {
      initializeFromURL();
      initialized = true;
    } else {
      // Watch for URL parameter changes after initialization
      syncStateWithURL();
    }
  });

  function initializeFromURL() {
    updateComponentStateFromURL();
  }

  function syncStateWithURL() {
    updateComponentStateFromURL();
  }

  function updateComponentStateFromURL() {
    if (params.days) {
      // Handle days parameter (shorthand for X days ago to today)
      const endDate = today(getLocalTimeZone());
      const startDate = endDate.subtract({ days: params.days - 1 });

      value = { start: startDate, end: endDate };

      // Call the callback
      onDateChange?.({
        from: startDate.toString(),
        to: endDate.toString(),
        days: params.days,
      });
    } else if (params.from && params.to) {
      // Handle explicit date range
      try {
        const startDate = parseDate(params.from);
        const endDate = parseDate(params.to);

        // Only update if the dates are actually different
        if (
          !value ||
          value.start?.compare(startDate) !== 0 ||
          value.end?.compare(endDate) !== 0
        ) {
          value = { start: startDate, end: endDate };

          // Call the callback for explicit date ranges
          onDateChange?.({
            from: startDate.toString(),
            to: endDate.toString(),
            days: undefined,
          });
        }
      } catch (error) {
        console.warn("Failed to parse date range from URL:", error);
        setDefaultRange();
      }
    } else if (!initialized) {
      // No URL parameters, use default (only on first load)
      setDefaultRange();
    }
  }

  function setDefaultRange() {
    setDayRange(defaultDays);
  }

  function setDayRange(daysCount: number) {
    const endDate = today(getLocalTimeZone());
    const startDate = endDate.subtract({ days: daysCount - 1 });

    value = { start: startDate, end: endDate };

    // Update URL parameters using sveltekit-search-params
    params.days = daysCount;
    params.from = startDate.toString();
    params.to = endDate.toString();

    // Call the callback
    onDateChange?.({
      from: startDate.toString(),
      to: endDate.toString(),
      days: daysCount,
    });
  }

  const pendingStart = $derived(value?.start && !value.end ? value.start : undefined);
  const isDateDisabled = $derived(outsideDaySpan(pendingStart, maxDays));

  function handleCalendarChange(newValue: DateRange | undefined) {
    if (newValue?.start && newValue?.end) {
      if (exceedsDaySpan(newValue.start.toString(), newValue.end.toString(), maxDays)) return;
      // Clear days parameter when manually selecting dates
      params.days = undefined;
      params.from = newValue.start.toString();
      params.to = newValue.end.toString();

      // Call the callback
      onDateChange?.({
        from: newValue.start.toString(),
        to: newValue.end.toString(),
        days: undefined,
      });
    }
  }
</script>

<div class="flex flex-wrap items-center justify-between gap-4">
  <!-- Date Range Calendar (left) -->
  <Popover.Root bind:open>
    <Popover.Trigger>
      {#snippet child({ props }: { props: Record<string, unknown> })}
        <Button
          {...props}
          variant="outline"
          class="w-56 justify-between font-normal"
        >
          {value?.start && value?.end
            ? formatMediumDateRange(
                value.start.toDate(getLocalTimeZone()),
                value.end.toDate(getLocalTimeZone()),
              )
            : "Select date"}
          <ChevronDownIcon />
        </Button>
      {/snippet}
    </Popover.Trigger>
    <Popover.Content class="w-auto overflow-hidden p-0" align="start">
      <RangeCalendar
        bind:value
        captionLayout="dropdown"
        locale={formatLocale()}
        onValueChange={handleCalendarChange}
        {isDateDisabled}
        {maxDays}
      />
    </Popover.Content>
  </Popover.Root>

  {#if showDaysPresets}
    <ToggleGroup.Root
      type="single"
      variant="segmented"
      size="sm"
      aria-label="Range"
      bind:value={
        () => selectedDays?.toString() ?? "",
        // A second click on the selected segment clears it; keep it and start the range again from today.
        (days: string) => setDayRange(days ? Number(days) : (selectedDays ?? defaultDays))
      }
    >
      {#each [1, 3, 7, 14, 30, 90] as daysOption (daysOption)}
        <ToggleGroup.Item value={daysOption.toString()}>
          {daysOption}d
          <span class="sr-only">
            <!-- eslint-disable-next-line count/no-count-guard -- one day is worded "today", not counted -->
            , {daysOption === 1 ? "today" : `last ${daysText(daysOption)}`}
          </span>
        </ToggleGroup.Item>
      {/each}
    </ToggleGroup.Root>
  {/if}
</div>
