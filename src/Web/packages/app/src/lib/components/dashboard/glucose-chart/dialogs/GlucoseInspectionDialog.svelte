<script lang="ts">
  import { missingSettingLabels } from "#lib/utils/missing-therapy-setting.svelte.js";
  import type { GlucoseThresholds, MissingTherapySetting } from "@nocturne/charts/core";
  import * as Dialog from "#lib/components/ui/dialog/index.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import { BasalDeliveryOrigin } from "@nocturne/charts/core";
  import {
    bgDelta,
    bgLabel,
    formatList,
    formatLocale,
    time,
    bgText,
  } from "#lib/utils/formatting.js";
  import { rangeSideOf, shownGlucose } from "#lib/utils/shown-glucose.svelte.js";
  import { getDataSourceDisplayName } from "#lib/utils/data-source-display.svelte.js";
  import { getDirectionInfo } from "#lib/utils/direction-info.svelte.js";
  import { chartSpanStateLabel } from "../chart-labels.svelte";
  import { useApsPrediction } from "./aps-prediction.svelte";
  import InspectionChart from "./InspectionChart.svelte";
  import type { GlucoseUnits } from "#lib/stores/appearance-store.svelte.js";
  import InspectionFooter from "./InspectionFooter.svelte";

  interface Props {
    glucoseUnits?: GlucoseUnits;
    open: boolean;
    timestamp: Date;
    glucoseValue: number;
    glucoseColor: string;
    /** The side of the sensor's range the reading was past, so the value is a stand-in. */
    outsideSensorRange?: string;
    /** The sensor marked the reading invalid: it has no range and no delta. */
    invalid?: boolean;
    direction?: string;
    previousGlucoseValue?: number;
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
    noInsulinActionTime?: boolean;
    cob?: number;
    cobMissingSettings?: readonly MissingTherapySetting[];
    basalRate?: number;
    scheduledBasalRate?: number;
    basalOrigin?: BasalDeliveryOrigin;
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
    glucoseColor,
    outsideSensorRange,
    invalid = false,
    direction,
    previousGlucoseValue,
    dataSource,
    glucoseData,
    thresholds,
    iob,
    noInsulinActionTime = false,
    cob,
    cobMissingSettings = [],
    basalRate,
    scheduledBasalRate,
    basalOrigin,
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

  const side = $derived(rangeSideOf(outsideSensorRange));
  const sourceDisplayName = $derived(getDataSourceDisplayName(dataSource));

  const aps = useApsPrediction(
    () => open,
    () => timestamp
  );

  // Determine range status (at-threshold is "In range", matching getGlucoseColor)
  const rangeStatus = $derived.by(() => {
    if (!thresholds) return null;
    if (glucoseValue > thresholds.high) return "High";
    if (glucoseValue < thresholds.low) return "Low";
    return "In range";
  });

  // eslint-disable-next-line shadcn/require-static-classes -- the only badge tinted by glucose range; a Badge variant per range would serve this one call site.
  const rangeBadgeClass = $derived.by(() => {
    if (!thresholds) return "";
    if (glucoseValue > thresholds.high)
      return "bg-glucose-high/20 text-glucose-high border-glucose-high/30";
    if (glucoseValue < thresholds.low)
      return "bg-glucose-very-low/20 text-glucose-very-low border-glucose-very-low/30";
    return "bg-glucose-in-range/20 text-glucose-in-range border-glucose-in-range/30";
  });

  // Delta from previous reading
  const delta = $derived(
    previousGlucoseValue != null && !invalid ? glucoseValue - previousGlucoseValue : null
  );

  // Format basal rate with origin context
  const basalDisplay = $derived.by(() => {
    if (basalRate == null) return null;
    let text = `${basalRate.toFixed(2)} U/hr`;
    if (scheduledBasalRate != null && basalOrigin === BasalDeliveryOrigin.Algorithm) {
      text += ` (sched: ${scheduledBasalRate.toFixed(2)})`;
    }
    return text;
  });
</script>

<Dialog.Root bind:open>
  <Dialog.Content class="max-w-lg max-h-[85vh] overflow-y-auto print:hidden">
    <Dialog.Header>
      <Dialog.Title class="flex items-center gap-3">
        {#if invalid}
          <span class="text-3xl font-bold text-muted-foreground">
            {bgText(glucoseValue, glucoseUnits)}
          </span>
          <span class="text-sm text-muted-foreground">{bgLabel(glucoseUnits)}</span>
          <Badge variant="outline">Sensor error</Badge>
        {:else}
          <span
            class="text-3xl font-bold text-(--glucose-color)"
            style:--glucose-color={glucoseColor}
          >
            {shownGlucose(glucoseValue, side, glucoseUnits)}
          </span>
          {#if !side}
            <span class="text-sm text-muted-foreground">{bgLabel(glucoseUnits)}</span>
          {/if}
          {#if rangeStatus}
            <Badge variant="outline" class={rangeBadgeClass}>
              {rangeStatus}
            </Badge>
          {/if}
        {/if}
        {#if direction}
          <span class="text-muted-foreground text-sm">{getDirectionInfo(direction).label}</span>
        {/if}
      </Dialog.Title>
      <Dialog.Description>
        {time(timestamp, { seconds: true })}
        &mdash;
        {timestamp.toLocaleDateString(formatLocale(), {
          month: "short",
          day: "numeric",
        })}
      </Dialog.Description>
    </Dialog.Header>

    <!-- Context section -->
    <div class="grid grid-cols-2 gap-x-4 gap-y-2 text-sm py-3">
      {#if delta != null}
        <span class="text-muted-foreground">Delta</span>
        <span class="font-medium">
          {bgDelta(delta, true, glucoseUnits)} {bgLabel(glucoseUnits)}
        </span>
      {/if}

      {#if iob != null}
        <span class="text-muted-foreground">IOB</span>
        <span class="font-medium">{iob.toFixed(1)} U</span>
      {:else if noInsulinActionTime}
        <span class="text-muted-foreground">IOB</span>
        <span class="font-medium">{missingSettingLabels(["insulin_action_time"])}</span>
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
