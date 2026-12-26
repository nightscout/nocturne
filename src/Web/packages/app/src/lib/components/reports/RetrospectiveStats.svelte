<script lang="ts">
  import * as Card from "#lib/components/ui/card/index.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import Droplet from "@lucide/svelte/icons/droplet";
  import Syringe from "@lucide/svelte/icons/syringe";
  import Apple from "@lucide/svelte/icons/apple";
  import Activity from "@lucide/svelte/icons/activity";
  import AlertTriangle from "@lucide/svelte/icons/triangle-alert";
  import RefreshCw from "@lucide/svelte/icons/refresh-cw";
  import { extendedBolusCountedWholeText } from "#lib/utils/extended-bolus-text.svelte.js";
  import { missingSettingLabels } from "#lib/utils/missing-therapy-setting.svelte.js";
  import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";
  import { getDirectionInfo } from "#lib/utils/direction-info.svelte.js";
  import { shownGlucose } from "#lib/utils/shown-glucose.svelte.js";
  import { deltaColorClass, shownDirection } from "@nocturne/ui/glucose";
  import { formatClock, formatGlucoseDelta, getUnitLabel } from "#lib/utils/formatting.js";
  import { getRetrospectiveData } from "#lib/api/generated/retrospectives.generated.remote.js";
  import { remoteErrorMessage } from "#lib/api/remote-error.js";

  interface Props {
    /** Unix timestamp in milliseconds to fetch data for */
    time: number;
  }

  let { time }: Props = $props();

  // Fetch retrospective data using remote function
  const retrospectiveQuery = $derived(getRetrospectiveData({ time }));

  // Get units preference
  const units = $derived(glucoseUnits.current);
  const unitLabel = $derived(getUnitLabel(units));

  // Format time for display
  const timeDisplay = $derived(formatClock(new Date(time)));
</script>

{#if !retrospectiveQuery.current && !retrospectiveQuery.error}
  <Card.Root variant="primary" class="@container">
    <Card.Header class="pb-2">
      <Card.Title class="flex items-center gap-2 text-base">
        <Activity class="h-4 w-4" />
        Status at {timeDisplay}
      </Card.Title>
    </Card.Header>
    <Card.Content>
      <div
        class="grid grid-cols-2 gap-x-4 @lg:grid-cols-4 @lg:gap-x-0 @lg:divide-x @lg:divide-border"
      >
        {#each [1, 2, 3, 4] as _, i (i)}
          <div class="flex flex-col gap-1 py-3 @lg:px-4 @lg:first:pl-0">
            <div class="flex items-center gap-1">
              <div class="h-4 w-4 rounded bg-muted-foreground/20 animate-pulse"></div>
              <div class="h-3 w-12 rounded bg-muted-foreground/20 animate-pulse"></div>
            </div>
            <div class="h-6 w-16 rounded bg-muted-foreground/20 animate-pulse mt-1"></div>
            <div class="h-3 w-20 rounded bg-muted-foreground/20 animate-pulse mt-1"></div>
          </div>
        {/each}
      </div>
    </Card.Content>
  </Card.Root>
{:else if retrospectiveQuery.error}
  {@const error = retrospectiveQuery.error}
  <Card.Root variant="destructive">
    <Card.Header class="pb-2">
      <Card.Title variant="destructive" class="flex items-center gap-2 text-base">
        <AlertTriangle class="h-4 w-4" />
        Error loading status
      </Card.Title>
    </Card.Header>
    <Card.Content>
      <div class="text-center space-y-3">
        <p class="text-sm text-muted-foreground">
          {remoteErrorMessage(error, "Failed to load retrospective data")}
        </p>
        <Button variant="outline" size="sm" onclick={() => retrospectiveQuery.refresh()}>
          <RefreshCw class="h-4 w-4 mr-2" />
          Try again
        </Button>
      </div>
    </Card.Content>
  </Card.Root>
{:else}
  {@const data = retrospectiveQuery.current}
  <Card.Root variant="primary" class="@container">
    <Card.Header class="pb-2">
      <Card.Title class="flex items-center gap-2 text-base">
        <Activity class="h-4 w-4" />
        Status at {timeDisplay}
      </Card.Title>
    </Card.Header>
    <Card.Content>
      <div
        class="grid grid-cols-2 gap-x-4 @lg:grid-cols-4 @lg:gap-x-0 @lg:divide-x @lg:divide-border"
      >
        <div class="flex flex-col gap-1 py-3 @lg:px-4 @lg:first:pl-0">
          <div class="flex items-center gap-1 text-muted-foreground">
            <Droplet class="h-4 w-4" />
            <span class="text-xs font-medium">Glucose</span>
          </div>
          {#if data?.glucose}
            {@const side = data.glucose.outsideSensorRange}
            {@const direction = shownDirection(data.glucose.direction, side)}
            {@const trend = direction === null ? null : getDirectionInfo(direction)}
            <div class="flex items-center gap-1">
              <span class="text-lg font-semibold tabular-nums">
                {shownGlucose(data.glucose.value ?? 0, side, units)}
              </span>
              {#if !side}
                <span class="text-sm text-muted-foreground">{unitLabel}</span>
              {/if}
            </div>
            <div class="flex items-center gap-1 text-sm {deltaColorClass(direction)}">
              {#if trend}
                <trend.icon class="h-4 w-4" aria-label={trend.label} />
              {/if}
              {#if data.glucose.delta !== null && data.glucose.delta !== undefined}
                <span class="tabular-nums">{formatGlucoseDelta(data.glucose.delta, units)}</span>
              {/if}
            </div>
          {:else}
            <span class="text-lg font-semibold text-muted-foreground">—</span>
            <span class="text-xs text-muted-foreground">No data</span>
          {/if}
        </div>

        <div class="flex flex-col gap-1 py-3 @lg:px-4 @lg:first:pl-0">
          <div class="flex items-center gap-1 text-muted-foreground">
            <Syringe class="h-4 w-4 text-insulin" />
            <span class="text-xs font-medium">IOB</span>
          </div>
          {#if data?.iob?.total != null}
            <div class="flex items-center gap-1">
              <span class="text-lg font-semibold tabular-nums">
                {data.iob.total.toFixed(2)}
              </span>
              <span class="text-sm text-muted-foreground">U</span>
            </div>
            <div class="flex items-center gap-2 text-xs text-muted-foreground">
              {#if data.iob.bolus != null}
                <span>Bolus: {data.iob.bolus.toFixed(1)}U</span>
              {/if}
              {#if data.iob.basal}
                <span>Basal: {data.iob.basal.toFixed(1)}U</span>
              {/if}
            </div>
            {#if data.iob.extendedBolusCountedWhole}
              <span class="text-xs text-muted-foreground">
                Extended bolus: {extendedBolusCountedWholeText()}
              </span>
            {/if}
          {:else}
            <span class="text-lg font-semibold text-muted-foreground">—</span>
            <span class="text-xs text-muted-foreground">
              {data?.iobMissingSettings?.length
                ? missingSettingLabels(data.iobMissingSettings)
                : "No data"}
            </span>
          {/if}
        </div>

        <div class="flex flex-col gap-1 py-3 @lg:px-4 @lg:first:pl-0">
          <div class="flex items-center gap-1 text-muted-foreground">
            <Apple class="h-4 w-4 text-entry-carbs" />
            <span class="text-xs font-medium">COB</span>
          </div>
          {#if data?.cob}
            <div class="flex items-center gap-1">
              <span class="text-lg font-semibold tabular-nums">
                {(data.cob.total ?? 0).toFixed(0)}
              </span>
              <span class="text-sm text-muted-foreground">g</span>
            </div>
            <div class="text-xs text-muted-foreground">Carbs on board</div>
          {:else}
            <span class="text-lg font-semibold text-muted-foreground">—</span>
            <span class="text-xs text-muted-foreground">
              {data?.cobMissingSettings?.length
                ? missingSettingLabels(data.cobMissingSettings)
                : "No data"}
            </span>
          {/if}
        </div>

        <div class="flex flex-col gap-1 py-3 @lg:px-4 @lg:first:pl-0">
          <div class="flex items-center gap-1 text-muted-foreground">
            <Activity class="h-4 w-4 text-entry-basal" />
            <span class="text-xs font-medium">Basal</span>
          </div>
          {#if data?.basal}
            <div class="flex items-center gap-1">
              <span class="text-lg font-semibold tabular-nums">
                {(data.basal.rate ?? 0).toFixed(2)}
              </span>
              <span class="text-sm text-muted-foreground">U/hr</span>
            </div>
            {#if data.basal.isTemp}
              <Badge variant="secondary">Temp</Badge>
            {:else}
              <span class="text-xs text-muted-foreground">Scheduled</span>
            {/if}
          {:else}
            <span class="text-lg font-semibold text-muted-foreground">—</span>
            <span class="text-xs text-muted-foreground">No data</span>
          {/if}
        </div>
      </div>
    </Card.Content>
  </Card.Root>
{/if}
