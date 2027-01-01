<script lang="ts">
  import { page } from "$app/state";
  import type { ApsSnapshot } from "#lib/api/index.js";
  import * as Card from "#lib/components/ui/card/index.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";
  import { formatClock, getUnitLabel, bgText, wholePercent } from "#lib/utils/formatting.js";
  import { estimated, loopGlucoseText } from "#lib/utils/shown-glucose.svelte.js";
  import Brain from "@lucide/svelte/icons/brain";
  import Syringe from "@lucide/svelte/icons/syringe";
  import Apple from "@lucide/svelte/icons/apple";
  import Target from "@lucide/svelte/icons/target";
  import Check from "@lucide/svelte/icons/check";
  import Minus from "@lucide/svelte/icons/minus";

  interface Props {
    snapshot: ApsSnapshot | null;
    /** The zone its times are read in; the viewer's when not given. */
    timeZone?: string;
  }

  let { snapshot, timeZone }: Props = $props();

  const units = $derived(glucoseUnits.current);
  const unitLabel = $derived(getUnitLabel(units));

  const snapshotTime = $derived(snapshot?.mills ? formatClock(snapshot.mills, { timeZone }) : null);

  const isEnacted = $derived(snapshot?.enacted ?? false);

  const totalIob = $derived(snapshot?.iob ?? 0);
  const basalIob = $derived(snapshot?.basalIob);
  const bolusIob = $derived(snapshot?.bolusIob);
</script>

{#if snapshot}
  <Card.Root class="@container">
    <Card.Header class="pb-2">
      <div class="flex flex-col gap-3 @lg:flex-row @lg:items-center @lg:justify-between">
        <Card.Title class="flex items-center gap-2 text-sm">
          <Brain class="h-4 w-4" />
          APS decision at {snapshotTime}
        </Card.Title>
        <Badge variant={isEnacted ? "success" : "outline"} class="shrink-0">
          {#if isEnacted}
            <Check class="h-3 w-3 mr-1" />
            Enacted
          {:else}
            Suggested
          {/if}
        </Badge>
      </div>
    </Card.Header>
    <Card.Content>
      <div class="grid grid-cols-2 @sm:grid-cols-4 gap-x-6 gap-y-3 text-sm">
        <!-- IOB -->
        <div>
          <div class="flex items-center gap-1 text-muted-foreground">
            <Syringe class="h-3 w-3" />
            IOB
          </div>
          <div class="font-medium tabular-nums">{totalIob.toFixed(2)}U</div>
          {#if basalIob != null && bolusIob != null}
            <div class="text-xs text-muted-foreground tabular-nums">
              {basalIob.toFixed(2)} basal / {bolusIob.toFixed(2)} bolus
            </div>
          {/if}
        </div>

        <!-- COB -->
        <div>
          <div class="flex items-center gap-1 text-muted-foreground">
            <Apple class="h-3 w-3" />
            COB
          </div>
          <div class="font-medium tabular-nums">{(snapshot.cob ?? 0).toFixed(0)}g</div>
        </div>

        <!-- Current BG -->
        <div>
          <div class="text-muted-foreground">Current BG</div>
          <div class="font-medium tabular-nums">
            {#if snapshot.currentBg}
              {loopGlucoseText(snapshot.currentBg, snapshot.currentBgOutsideSensorRange, units)}
            {:else}
              <Minus class="h-4 w-4 text-muted-foreground" />
            {/if}
          </div>
        </div>

        <!-- Eventual BG -->
        <div>
          <div class="flex items-center gap-1 text-muted-foreground">
            <Target class="h-3 w-3" />
            Eventual BG
          </div>
          <div class="font-medium tabular-nums">
            {#if snapshot.eventualBg}
              {estimated(bgText(snapshot.eventualBg, units), snapshot.forecastIsEstimate)}
              {unitLabel}
            {:else}
              <Minus class="h-4 w-4 text-muted-foreground" />
            {/if}
          </div>
        </div>

        <!-- Target BG -->
        {#if !page.data.isShareHost}
          <div>
            <div class="text-muted-foreground">Target</div>
            <div class="font-medium tabular-nums">
              {#if snapshot.targetBg}
                {bgText(snapshot.targetBg, units)} {unitLabel}
              {:else}
                <Minus class="h-4 w-4 text-muted-foreground" />
              {/if}
            </div>
          </div>
        {/if}

        <!-- Sensitivity -->
        <div>
          <div class="text-muted-foreground">Sensitivity</div>
          <div class="font-medium tabular-nums">
            {#if snapshot.sensitivityRatio}
              {wholePercent(snapshot.sensitivityRatio * 100)}
            {:else}
              <Minus class="h-4 w-4 text-muted-foreground" />
            {/if}
          </div>
        </div>

        <!-- Enacted Action -->
        {#if isEnacted}
          <div>
            <div class="text-muted-foreground">Temp basal</div>
            <div class="font-medium tabular-nums">
              {#if snapshot.enactedRate != null}
                {snapshot.enactedRate.toFixed(2)}U/hr
                {#if snapshot.enactedDuration}
                  <span class="text-xs text-muted-foreground">({snapshot.enactedDuration}m)</span>
                {/if}
              {:else}
                <Minus class="h-4 w-4 text-muted-foreground" />
              {/if}
            </div>
          </div>
          {#if snapshot.enactedBolusVolume && snapshot.enactedBolusVolume > 0}
            <div>
              <div class="text-muted-foreground">Auto-bolus</div>
              <div class="font-medium tabular-nums">{snapshot.enactedBolusVolume.toFixed(2)}U</div>
            </div>
          {/if}
        {:else if snapshot.recommendedBolus != null && snapshot.recommendedBolus > 0}
          <div>
            <div class="text-muted-foreground">Recommended</div>
            <div class="font-medium tabular-nums">{snapshot.recommendedBolus.toFixed(2)}U</div>
          </div>
        {/if}
      </div>
      {#if snapshot.reason}
        <div class="mt-3 border-t pt-3 text-sm">
          <div class="text-muted-foreground">Reason</div>
          <p class="wrap-anywhere">{snapshot.reason}</p>
        </div>
      {/if}
    </Card.Content>
  </Card.Root>
{/if}
