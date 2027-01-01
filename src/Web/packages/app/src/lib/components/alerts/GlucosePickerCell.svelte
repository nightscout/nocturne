<script lang="ts">
  import type { DateValue } from "@internationalized/date";
  import { getLocalTimeZone } from "@internationalized/date";
  import { cn } from "#lib/utils/index.js";
  import GlucoseSparkline from "#lib/components/calendar/GlucoseSparkline.svelte";
  import type { SparklineEntry } from "#lib/components/calendar/sparkline-entry.js";
  import { formatLocale } from "#lib/utils/formatting.js";

  interface Props {
    date: DateValue;
    entries: SparklineEntry[];
    /** The top of the glucose axis in mg/dL, one for every cell of the grid. */
    ceiling: number | null;
    inMonth: boolean;
    disabled?: boolean;
    selected?: boolean;
    isToday?: boolean;
    /** True when this date falls inside a selected range (exclusive of endpoints). */
    inRange?: boolean;
    /** True when this is the range start. */
    isStart?: boolean;
    /** True when this is the range end. */
    isEnd?: boolean;
    locale?: string;
    onclick?: () => void;
  }

  let {
    date,
    entries,
    ceiling,
    inMonth,
    disabled = false,
    selected = false,
    isToday = false,
    inRange = false,
    isStart = false,
    isEnd = false,
    locale: localeProp,
    onclick,
  }: Props = $props();

  const locale = $derived(localeProp ?? formatLocale());

  const tz = getLocalTimeZone();

  const ariaLabel = $derived(
    date.toDate(tz).toLocaleDateString(locale, {
      weekday: "long",
      year: "numeric",
      month: "long",
      day: "numeric",
    })
  );
</script>

<!-- eslint-disable-next-line no-restricted-syntax -- calendar day cell drawing a glucose sparkline -->
<button
  type="button"
  {disabled}
  {onclick}
  aria-label={ariaLabel}
  aria-pressed={selected || isStart || isEnd}
  class={cn(
    "relative h-16 w-full rounded-md border bg-background overflow-hidden transition-colors",
    "focus:outline-hidden focus:-outline-offset-2 focus:ring-2 focus:ring-primary focus:ring-inset",
    inMonth ? "border-border/60" : "border-transparent opacity-40",
    disabled && "cursor-not-allowed opacity-30",
    !disabled && "hover:bg-muted/40",
    (selected || isStart || isEnd) && "ring-2 ring-primary border-primary system-mark",
    isToday && !(selected || isStart || isEnd) && "ring-1 ring-primary/60 today-mark",
    inRange && !isStart && !isEnd && "bg-primary/10 border-primary/30 system-mark"
  )}
>
  <span
    class={cn(
      "absolute top-1 left-1.5 text-2xs font-medium z-10 tabular-nums",
      inMonth ? "text-foreground" : "text-muted-foreground",
      (selected || isStart || isEnd) && "text-primary"
    )}
  >
    {date.day}
  </span>
  {#if entries.length > 0}
    <div class="absolute inset-0 pt-3.5 pointer-events-none">
      <GlucoseSparkline {entries} {ceiling} />
    </div>
  {/if}
</button>
