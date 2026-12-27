<script lang="ts">
  import { getRecordZone } from "#lib/hooks/record-zone.svelte.js";
  import { missingSettingLabels } from "#lib/utils/missing-therapy-setting.svelte.js";
  import type { GlucoseThresholds, MissingTherapySetting } from "@nocturne/charts/core";
  import * as Dialog from "#lib/components/ui/dialog/index.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import { BasalDeliveryOrigin } from "@nocturne/charts/core";
  import {
    bgDelta,
    bgLabel,
    formatInsulinDisplay,
    formatList,
    formatShortDate,
    time,
    bgText,
  } from "#lib/utils/formatting.js";
  import { basalCountedByBolusText } from "#lib/utils/extended-bolus-text.svelte.js";
  import { rangeSideOf, shownGlucose } from "#lib/utils/shown-glucose.svelte.js";
  import { getDataSourceDisplayName } from "#lib/utils/data-source-display.svelte.js";
  import { glucoseTextColor } from "#lib/utils/glucose-status.js";
  import { getDirectionInfo } from "#lib/utils/direction-info.svelte.js";
  import { shownDirection } from "@nocturne/ui/glucose";
  import { chartSpanStateLabel } from "../chart-labels.svelte";
  import { useApsPrediction } from "./aps-prediction.svelte";
  import InspectionChart from "./InspectionChart.svelte";
  import type { GlucoseUnits } from "#lib/stores/appearance-store.svelte.js";
  import InspectionFooter from "./InspectionFooter.svelte";

  interface Props {
    glucoseUnits?: GlucoseUnits;
    open: boolean;
    timestamp: Date;
    /** Absent when no reading is near the time. */
    glucoseValue?: number;
    glucoseColor?: string;
    /** The side of the sensor's range the reading was past, so the value is a stand-in. */
    outsideSensorRange?: string;
    /** The sensor marked the reading invalid: it has no range and no delta. */
    invalid?: boolean;
    direction?: string;
    previousGlucoseValue?: number;
    minutesSincePrevious?: number;
    dataSource?: string;
    glucoseData: {
      time: Date;
      sgv: number;
      color: string;
      startsRun?: boolean;
      outsideSensorRange?: string;
    }[];
    /** Null while the person's are not known. */
    thresholds: GlucoseThresholds | null;
    iob?: number;
    iobMissingSettings?: readonly MissingTherapySetting[];
    cob?: number;
    cobMissingSettings?: readonly MissingTherapySetting[];
    basalRate?: number;
    scheduledBasalRate?: number;
    basalOrigin?: BasalDeliveryOrigin;
    /** The bolus that is the same insulin as the extended bolus in the basal. */
    basalCountedByBolus?: { insulin: number; time: Date };
    pumpMode?: string;
    overrideState?: string;
    profileName?: string;
    activityStates?: string[];
    hasDeliveryContext: boolean;
    hasTreatmentContext: boolean;
    onClose: () => void;
    onNavigateDelivery?: () => void;
    onNavigateTreatment?: () => void;
  }

  let {
    open = $bindable(),
    timestamp,
    glucoseValue,
    glucoseColor = "var(--muted-foreground)",
    outsideSensorRange,
    invalid = false,
    direction,
    previousGlucoseValue,
    minutesSincePrevious,
    dataSource,
    glucoseData,
    thresholds,
    iob,
    iobMissingSettings = [],
    cob,
    cobMissingSettings = [],
    basalRate,
    scheduledBasalRate,
    basalOrigin,
    basalCountedByBolus,
    pumpMode,
    overrideState,
    profileName,
    activityStates,
    hasDeliveryContext,
    hasTreatmentContext,
    onClose,
    onNavigateDelivery,
    onNavigateTreatment,
    glucoseUnits,
  }: Props = $props();

  const zone = getRecordZone();

  const side = $derived(rangeSideOf(outsideSensorRange));
  const sourceDisplayName = $derived(getDataSourceDisplayName(dataSource));

  const aps = useApsPrediction(
    () => open,
    () => timestamp
  );

  // Determine range status (at-threshold is "In range", matching getGlucoseColor)
  const rangeStatus = $derived.by(() => {
    if (!thresholds || glucoseValue === undefined) return null;
    if (glucoseValue > thresholds.high) return "High";
    if (glucoseValue < thresholds.low) return "Low";
    return "In range";
  });

  // Delta from previous reading
  const delta = $derived(
    glucoseValue !== undefined && previousGlucoseValue != null && !invalid
      ? glucoseValue - previousGlucoseValue
      : null
  );

  // Format basal rate with origin context
  const basalDisplay = $derived.by(() => {
    if (basalRate == null) return null;
    let text = `${basalRate.toFixed(2)} U/hr`;
    if (
      scheduledBasalRate != null &&
      (basalOrigin === BasalDeliveryOrigin.Algorithm ||
        basalOrigin === BasalDeliveryOrigin.ExtendedBolus)
    ) {
      text += ` (sched: ${scheduledBasalRate.toFixed(2)})`;
    }
    return text;
  });
</script>

<Dialog.Root bind:open>
  <Dialog.Content class="max-w-lg max-h-[85vh] overflow-y-auto print:hidden">
    <Dialog.Header>
      <Dialog.Title class="flex items-center gap-3">
        {#if glucoseValue === undefined}
          <span class="text-muted-foreground">No glucose reading at this time</span>
        {:else if invalid}
          <span class="text-3xl font-bold text-muted-foreground">
            {bgText(glucoseValue, glucoseUnits)}
          </span>
          <span class="text-sm text-muted-foreground">{bgLabel(glucoseUnits)}</span>
          <Badge variant="outline">Sensor error</Badge>
        {:else}
          <span
            class="text-3xl font-bold text-(--glucose-text)"
            style:--glucose-text={glucoseTextColor(glucoseColor)}
          >
            {shownGlucose(glucoseValue, side, glucoseUnits)}
          </span>
          {#if !side}
            <span class="text-sm text-muted-foreground">{bgLabel(glucoseUnits)}</span>
          {/if}
          {#if rangeStatus}
            <!-- eslint-disable shadcn/no-restyle -- the only badge tinted by the reading's own color; a Badge variant would serve this one call site. -->
            <Badge
              variant="outline"
              class="border-(--glucose-color)/30 bg-(--glucose-color)/20 text-(--glucose-text)"
              style="--glucose-color: {glucoseColor}; --glucose-text: {glucoseTextColor(
                glucoseColor
              )}"
            >
              {rangeStatus}
            </Badge>
            <!-- eslint-enable shadcn/no-restyle -->
          {/if}
        {/if}
        {#if direction && shownDirection(direction, side) !== null}
          <span class="text-muted-foreground text-sm">{getDirectionInfo(direction).label}</span>
        {/if}
      </Dialog.Title>
      <Dialog.Description>
        {time(timestamp, { seconds: true, timeZone: zone.current })}
        &mdash;
        {formatShortDate(timestamp, false, zone.current)}
      </Dialog.Description>
    </Dialog.Header>

    <!-- Context section -->
    <div class="grid grid-cols-2 gap-x-4 gap-y-2 text-sm py-3">
      {#if delta != null}
        <span class="text-muted-foreground">Delta</span>
        <span class="font-medium">
          {bgDelta(delta, true, glucoseUnits)}
          {bgLabel(glucoseUnits)}
          {#if minutesSincePrevious !== undefined}
            in {minutesSincePrevious} min
          {/if}
        </span>
      {/if}

      {#if iob != null}
        <span class="text-muted-foreground">IOB</span>
        <span class="font-medium">{iob.toFixed(1)} U</span>
      {:else if iobMissingSettings.length > 0}
        <span class="text-muted-foreground">IOB</span>
        <span class="font-medium">{missingSettingLabels(iobMissingSettings)}</span>
      {/if}

      {#if cob != null && cob > 0}
        <span class="text-muted-foreground">COB</span>
        <span class="font-medium">{cob.toFixed(0)} g</span>
      {:else if cob == null && cobMissingSettings.length > 0}
        <span class="text-muted-foreground">COB</span>
        <span class="font-medium">
          {missingSettingLabels(cobMissingSettings)}
        </span>
      {/if}

      {#if basalDisplay}
        <span class="text-muted-foreground">Basal</span>
        <span class="font-medium">{basalDisplay}</span>
        {#if basalCountedByBolus}
          <span class="col-span-full text-xs text-muted-foreground">
            {basalCountedByBolusText(
              formatInsulinDisplay(basalCountedByBolus.insulin),
              time(basalCountedByBolus.time, { timeZone: zone.current })
            )}
          </span>
        {/if}
      {/if}

      {#if pumpMode}
        <span class="text-muted-foreground">Pump mode</span>
        <span class="font-medium">{chartSpanStateLabel(pumpMode)}</span>
      {/if}

      {#if overrideState}
        <span class="text-muted-foreground">Override</span>
        <span class="font-medium">{chartSpanStateLabel(overrideState)}</span>
      {/if}

      {#if profileName}
        <span class="text-muted-foreground">Profile</span>
        <span class="font-medium">{profileName}</span>
      {/if}

      {#if activityStates && activityStates.length > 0}
        <span class="text-muted-foreground">Activities</span>
        <span class="font-medium">{formatList(activityStates.map(chartSpanStateLabel))}</span>
      {/if}

      {#if sourceDisplayName}
        <span class="text-muted-foreground">Source</span>
        <span class="font-medium">{sourceDisplayName}</span>
      {/if}
    </div>

    <InspectionChart
      {glucoseUnits}
      {glucoseData}
      centerTime={timestamp}
      predictionData={aps.predictionData}
      {thresholds}
      beforeMs={15 * 60 * 1000}
      afterMs={3 * 60 * 60 * 1000}
    />

    <InspectionFooter
      onNavigateDelivery={hasDeliveryContext ? onNavigateDelivery : undefined}
      onNavigateTreatment={hasTreatmentContext ? onNavigateTreatment : undefined}
      {onClose}
    />
  </Dialog.Content>
</Dialog.Root>
