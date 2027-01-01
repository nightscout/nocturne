<script lang="ts">
  import Calendar from "@lucide/svelte/icons/calendar";
  import ChevronLeft from "@lucide/svelte/icons/chevron-left";
  import ChevronRight from "@lucide/svelte/icons/chevron-right";
  import { Button } from "#lib/components/ui/button/index.js";
  import * as ToggleGroup from "#lib/components/ui/toggle-group/index.js";
  import { Switch } from "#lib/components/ui/switch/index.js";
  import { Label } from "#lib/components/ui/label/index.js";

  type ViewMode = "tir" | "profile";

  interface Props {
    viewDate: Date;
    viewMode: ViewMode;
    isCurrentMonth: boolean;
    MONTH_NAMES: string[];
    previousMonth: () => void;
    nextMonth: () => void;
    goToToday: () => void;
    setViewMode: (mode: ViewMode) => void;
    showTirPercent: boolean;
    setShowTirPercent: (show: boolean) => void;
  }

  let {
    viewDate,
    viewMode = $bindable(),
    isCurrentMonth,
    MONTH_NAMES,
    previousMonth,
    nextMonth,
    goToToday,
    setViewMode,
    showTirPercent,
    setShowTirPercent,
  }: Props = $props();

  const currentMonth = $derived(viewDate.getMonth());
  const currentYear = $derived(viewDate.getFullYear());
</script>

<div
  class="@container border-b bg-background/95 backdrop-blur supports-backdrop-filter:bg-background/60"
>
  <div class="flex flex-wrap items-center justify-between gap-2 p-4">
    <div class="flex items-center gap-4">
      <Calendar class="h-6 w-6 text-muted-foreground" />
      <h1 class="text-2xl font-bold">Calendar</h1>
    </div>

    <!-- Navigation Controls -->
    <div class="flex flex-wrap items-center gap-2">
      <Button variant="outline" size="icon" onclick={previousMonth} aria-label="Previous month">
        <ChevronLeft class="h-4 w-4" />
      </Button>
      <div class="text-lg font-semibold text-center @md:min-w-[180px]">
        {MONTH_NAMES[currentMonth]}
        {currentYear}
      </div>
      <Button variant="outline" size="icon" onclick={nextMonth} aria-label="Next month">
        <ChevronRight class="h-4 w-4" />
      </Button>
      {#if !isCurrentMonth}
        <Button variant="outline" size="sm" onclick={goToToday}>Today</Button>
      {/if}
    </div>
  </div>

  <!-- Legend and View Toggle -->
  <div class="flex flex-wrap items-center justify-between gap-x-4 gap-y-2 px-4 pb-3">
    <div class="flex flex-wrap items-center gap-3 @xl:gap-6">
      <!-- View Mode Toggle -->
      <ToggleGroup.Root
        type="single"
        value={viewMode}
        onValueChange={(value: string) =>
          (value === "tir" || value === "profile") && setViewMode(value)
        }
        variant="segmented"
        size="xs"
      >
        <ToggleGroup.Item value="tir">TIR</ToggleGroup.Item>
        <ToggleGroup.Item value="profile">Profile</ToggleGroup.Item>
      </ToggleGroup.Root>

      {#if viewMode === "tir"}
        <div class="flex items-center gap-2">
          <Switch
            id="calendar-show-tir-percent"
            checked={showTirPercent}
            onCheckedChange={setShowTirPercent}
          />
          <Label for="calendar-show-tir-percent" variant="option">Show TIR %</Label>
        </div>
      {/if}

      <!-- Glucose colors -->
      <div class="flex flex-wrap items-center gap-x-3 gap-y-1">
        <div class="flex items-center gap-1.5">
          <div class="h-3 w-3 rounded bg-glucose-very-high color-key"></div>
          <span class="text-sm">Very high</span>
        </div>
        <div class="flex items-center gap-1.5">
          <div class="h-3 w-3 rounded bg-glucose-high color-key"></div>
          <span class="text-sm">High</span>
        </div>
        <div class="flex items-center gap-1.5">
          <div class="h-3 w-3 rounded bg-glucose-in-range color-key"></div>
          <span class="text-sm">In range</span>
        </div>
        <div class="flex items-center gap-1.5">
          <div class="h-3 w-3 rounded bg-glucose-low color-key"></div>
          <span class="text-sm">Low</span>
        </div>
        <div class="flex items-center gap-1.5">
          <div class="h-3 w-3 rounded bg-glucose-very-low color-key"></div>
          <span class="text-sm">Very low</span>
        </div>
      </div>

      <!-- Mode-specific explanation -->
      {#if viewMode === "profile"}
        <div
          class="hidden @2xl:flex items-center gap-3 text-xs text-muted-foreground border-l pl-4"
        >
          <span>Daily glucose profile</span>
          <span>·</span>
          <span>Green band = target range</span>
        </div>
      {/if}
    </div>
    <div class="hidden @xl:block text-sm text-muted-foreground">
      Select any day to view detailed report
    </div>
  </div>
</div>
