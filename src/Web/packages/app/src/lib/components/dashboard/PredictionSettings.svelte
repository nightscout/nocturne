<script lang="ts">
  import { DEFAULT_PREDICTION_DISPLAY_MODE } from "#lib/stores/chart-defaults.js";
  import * as ToggleGroup from "#lib/components/ui/toggle-group/index.js";
  import {
    Select,
    SelectContent,
    SelectItem,
    SelectTrigger,
  } from "#lib/components/ui/select/index.js";
  import { Skeleton } from "#lib/components/ui/skeleton/index.js";
  import AlertCircle from "@lucide/svelte/icons/circle-alert";
  import RefreshCw from "@lucide/svelte/icons/refresh-cw";
  import { Button } from "#lib/components/ui/button/index.js";
  import { predictionMinutes, predictionEnabled } from "#lib/stores/appearance-store.svelte.js";

  import { PredictionDisplayMode as PredictionDisplayModeName } from "@nocturne/api-client";
  import type { PredictionDisplayMode } from "#lib/stores/appearance-store.svelte.js";
  import { getChartOptions } from "#lib/api/generated/metadatas.generated.remote.js";
  import { predictionModeToggle } from "#lib/utils/chart-option-labels.svelte.js";
  import { hoursText } from "#lib/utils/count-phrases.svelte.js";

  interface Props {
    /** Whether to show prediction controls (from parent) */
    showPredictions?: boolean;
    /** Current prediction display mode */
    predictionMode?: PredictionDisplayMode;
    /** Callback when prediction mode changes */
    onPredictionModeChange?: (mode: PredictionDisplayMode) => void;
  }

  let {
    showPredictions = true,
    predictionMode = DEFAULT_PREDICTION_DISPLAY_MODE,
    onPredictionModeChange,
  }: Props = $props();

  const options = getChartOptions();

  /** The modes the toggle group below offers, in the order the server lists them. */
  const toggles = $derived(
    Object.values(PredictionDisplayModeName).flatMap((mode) => {
      const toggle = predictionModeToggle(mode);
      return toggle ? [{ mode, ...toggle }] : [];
    })
  );

  function minutesLabel(minutes: number): string {
    return minutes < 60 ? `${minutes} min` : hoursText(minutes / 60);
  }

  // Handle mode changes via callback
  function handleModeChange(value: string | undefined) {
    const mode = toggles.find((toggle) => toggle.mode === value)?.mode;
    if (mode && onPredictionModeChange) {
      onPredictionModeChange(mode);
    }
  }

  // Sync prediction mode with algorithm settings model on mount
</script>

<svelte:boundary>
  {#snippet pending()}
    <!-- Loading state skeleton -->
    <div class="flex items-center gap-2">
      <!-- Skeleton for mode selector -->
      <div class="bg-muted rounded-lg p-0.5 flex gap-0.5">
        {#each [1, 2, 3, 4, 5] as _, i (i)}
          <Skeleton class="h-6 w-10 rounded-md" />
        {/each}
      </div>
      <!-- Skeleton for time selector -->
      <Skeleton class="h-7 w-[90px] rounded-md" />
    </div>
  {/snippet}

  {#snippet failed(_error, reset)}
    <!-- Error state with retry -->
    <div class="flex items-center gap-2 text-xs">
      <AlertCircle class="h-4 w-4 text-destructive" />
      <span class="text-destructive">Predictions unavailable</span>
      <Button variant="ghost" size="xs" onclick={reset}>
        <RefreshCw class="h-3 w-3 mr-1" />
        Retry
      </Button>
    </div>
  {/snippet}

  <!-- Normal prediction controls -->
  <div class="flex items-center gap-2">
    <!-- Prediction mode selector -->
    <!-- Only show mode selector if predictions are enabled in settings/store AND prop overrides -->
    {#if showPredictions && predictionEnabled.current}
      <ToggleGroup.Root
        type="single"
        value={predictionMode}
        onValueChange={handleModeChange}
        variant="segmented"
        size="xs"
      >
        {#each toggles as toggle (toggle.mode)}
          <ToggleGroup.Item value={toggle.mode} title={toggle.title}>
            {toggle.label}
          </ToggleGroup.Item>
        {/each}
      </ToggleGroup.Root>
    {/if}

    <!-- Prediction time/enable selector -->
    {#if showPredictions}
      <Select
        type="single"
        value={predictionEnabled.current ? predictionMinutes.current.toString() : "disabled"}
        onValueChange={(v) => {
          if (v === "disabled") {
            predictionEnabled.current = false;
          } else {
            predictionEnabled.current = true;
            predictionMinutes.current = parseInt(v);
          }
        }}
      >
        <SelectTrigger size="xs" class="w-[90px]">
          <div class="flex items-center gap-1.5 truncate">
            {#if !predictionEnabled.current}
              <span class="text-muted-foreground">Off</span>
            {:else}
              <span>
                {predictionMinutes.current < 60
                  ? `${predictionMinutes.current}m`
                  : `${predictionMinutes.current / 60}h`}
              </span>
            {/if}
          </div>
        </SelectTrigger>
        <SelectContent size="xs">
          <SelectItem value="disabled">Disable</SelectItem>
          {#each options.current?.predictionMinutes ?? [] as minutes (minutes)}
            <SelectItem value={String(minutes)}>
              {minutesLabel(minutes)}
            </SelectItem>
          {/each}
        </SelectContent>
      </Select>
    {/if}
  </div>
</svelte:boundary>
