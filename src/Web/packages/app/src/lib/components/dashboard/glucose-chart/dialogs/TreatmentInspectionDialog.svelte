<script lang="ts">
  import { getRecordZone } from "#lib/hooks/record-zone.svelte.js";
  import { rangeSideOf, shownGlucose } from "#lib/utils/shown-glucose.svelte.js";
  import { missingSettingLabels } from "#lib/utils/missing-therapy-setting.svelte.js";
  import type { GlucoseThresholds, MissingTherapySetting } from "@nocturne/charts/core";
  import { formatInsulinToCarbRatio, bgText, typedPercent } from "#lib/utils/formatting.js";
  import * as Dialog from "#lib/components/ui/dialog/index.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import { Item } from "#lib/components/ui/item/index.js";
  import Syringe from "@lucide/svelte/icons/syringe";
  import {
    bgLabel,
    formatCarbDisplay,
    formatInsulinDisplay,
    formatShortDate,
    time,
  } from "#lib/utils/formatting.js";
  import { extendedPartInBasalText } from "#lib/utils/extended-bolus-text.svelte.js";
  import { getDataSourceDisplayName } from "#lib/utils/data-source-display.svelte.js";
  import { entryDetails, entryLabel, entrySummary } from "#lib/utils/entry-summary.svelte.js";
  import type { BolusCalculation } from "#lib/api/index.js";
  import type { MealPeriod } from "@nocturne/charts/core";
  import { CalculationType } from "#lib/api/index.js";
  import type { EntryRecord } from "#lib/constants/entry-categories.js";
  import { entryCategoryName } from "#lib/constants/entry-category-labels.svelte.js";
  import { ENTRY_CATEGORIES } from "#lib/constants/entry-categories.js";
  import { getAll as getBolusCalculations } from "#lib/api/generated/bolusCalculations.generated.remote.js";
  import { carbMarkerName } from "../meal-period-labels.svelte";
  import { useApsPrediction } from "./aps-prediction.svelte";
  import { inspectionSearchWindow } from "./inspection-window";
  import InspectionChart from "./InspectionChart.svelte";
  import type { GlucoseUnits } from "#lib/stores/appearance-store.svelte.js";
  import InspectionFooter from "./InspectionFooter.svelte";

  const sourceOf = ({ data }: EntryRecord) => data.dataSource ?? data.device;

  interface Props {
    glucoseUnits?: GlucoseUnits;
    open: boolean;
    timestamp: Date;
    bolusInsulin?: number;
    bolusType?: string;
    bolusDataSource?: string;
    /** The basal area shows when the extended part of the bolus was given. */
    extendedPartInBasal?: boolean;
    carbGrams?: number;
    carbLabel?: string;
    carbMealPeriod?: MealPeriod;
    carbDataSource?: string;
    /** The entry to show, whatever its kind, in place of the doses and carbs near a time. */
    entry?: EntryRecord | null;
    correlatedRecords?: EntryRecord[];
    iob?: number;
    iobMissingSettings?: readonly MissingTherapySetting[];
    cob?: number;
    cobMissingSettings?: readonly MissingTherapySetting[];
    glucoseValue?: number;
    /** The side of the sensor's range the reading was past, so the value is a stand-in. */
    outsideSensorRange?: string;
    /** The readings around the entry; no chart without them. */
    glucoseData?: {
      time: Date;
      sgv: number;
      color: string;
      startsRun?: boolean;
      outsideSensorRange?: string;
    }[];
    /** Null while the person's are not known. */
    thresholds?: GlucoseThresholds | null;
    hasGlucoseContext?: boolean;
    hasDeliveryContext?: boolean;
    onClose: () => void;
    onNavigateGlucose?: () => void;
    onNavigateDelivery?: () => void;
    onEditEntry?: () => void;
  }

  let {
    open = $bindable(),
    timestamp,
    entry,
    bolusInsulin = entry?.kind === "bolus" ? entry.data.insulin : undefined,
    bolusType = entry?.kind === "bolus" ? entry.data.bolusType : undefined,
    bolusDataSource = entry?.kind === "bolus" ? sourceOf(entry) : undefined,
    extendedPartInBasal = false,
    carbGrams = entry?.kind === "carbs" ? entry.data.carbs : undefined,
    carbLabel,
    carbMealPeriod,
    carbDataSource = entry?.kind === "carbs" ? sourceOf(entry) : undefined,
    correlatedRecords,
    iob,
    iobMissingSettings = [],
    cob,
    cobMissingSettings = [],
    glucoseValue,
    outsideSensorRange,
    glucoseData,
    thresholds = null,
    hasGlucoseContext = false,
    hasDeliveryContext = false,
    onClose,
    onNavigateGlucose,
    onNavigateDelivery,
    onEditEntry,
    glucoseUnits,
  }: Props = $props();

  const zone = getRecordZone();

  const bolusSourceName = $derived(getDataSourceDisplayName(bolusDataSource));
  /** The entry, when it has neither a dose nor carbs to head the dialog. */
  const plainEntry = $derived(bolusInsulin == null && carbGrams == null ? entry : null);
  const plainSourceName = $derived(
    plainEntry ? getDataSourceDisplayName(sourceOf(plainEntry)) : null
  );
  const carbName = $derived(carbMarkerName({ label: carbLabel, mealPeriod: carbMealPeriod }));
  const carbSourceName = $derived(getDataSourceDisplayName(carbDataSource));
  // Show a single "Source" row if both come from the same source, otherwise per-treatment sources
  const unifiedSourceName = $derived(
    bolusSourceName && carbSourceName && bolusSourceName === carbSourceName ? bolusSourceName : null
  );

  let bolusCalc: BolusCalculation | null = $state(null);

  const aps = useApsPrediction(
    () => open && glucoseData != null,
    () => timestamp
  );

  // Build the treatment header summary
  const treatmentSummary = $derived.by(() => {
    const parts: string[] = [];
    if (bolusInsulin != null) {
      const units = formatInsulinDisplay(bolusInsulin);
      parts.push(bolusType ? `${units}U ${bolusType}` : `${units}U bolus`);
    }
    if (carbGrams != null) {
      let carbText = `${formatCarbDisplay(carbGrams)}g carbs`;
      if (carbName) carbText += ` (${carbName})`;
      parts.push(carbText);
    }
    return parts.join(" + ");
  });

  // Build the chart center label
  const chartLabel = $derived.by(() => {
    if (bolusInsulin != null && carbGrams != null) {
      return `${formatInsulinDisplay(bolusInsulin)}U + ${formatCarbDisplay(carbGrams)}g`;
    }
    if (bolusInsulin != null) return `${formatInsulinDisplay(bolusInsulin)}U bolus`;
    if (carbGrams != null) return `${formatCarbDisplay(carbGrams)}g carbs`;
    return undefined;
  });

  // Calculation type badge styling
  const calcTypeBadgeVariant = $derived.by(() => {
    switch (bolusCalc?.calculationType) {
      case CalculationType.Suggested:
        return "info" as const;
      case CalculationType.Manual:
        return "warning" as const;
      case CalculationType.Automatic:
        return "success" as const;
      default:
        return "secondary" as const;
    }
  });

  /** Whether a calculation was made for the entry shown: one near its time can be for another dose. */
  function isOfEntry(calculation: BolusCalculation, of: EntryRecord): boolean {
    const { correlationId } = of.data;
    if (correlationId && calculation.correlationId === correlationId) return true;
    return (
      of.kind === "bolus" &&
      of.data.bolusCalculationId != null &&
      calculation.id === of.data.bolusCalculationId
    );
  }

  // Fetch the bolus calculation behind the treatment on open
  $effect(() => {
    bolusCalc = null;
    if (!open || plainEntry) return;
    let cancelled = false;
    const { from, to } = inspectionSearchWindow(timestamp);
    getBolusCalculations({ from, to, limit: entry ? 100 : 1, sort: "timestamp_desc" })
      .then((result) => {
        if (cancelled) return;
        const found = result?.data ?? [];
        bolusCalc = (entry ? found.find((one) => isOfEntry(one, entry)) : found[0]) ?? null;
      })
      .catch(() => {
        /* Bolus calculation data is optional */
      });
    return () => {
      cancelled = true;
    };
  });
</script>

<Dialog.Root bind:open>
  <Dialog.Content class="max-w-lg max-h-[85vh] overflow-y-auto print:hidden">
    <Dialog.Header>
      <Dialog.Title class="flex items-center gap-3 flex-wrap">
        {#if bolusInsulin != null}
          <Badge variant={ENTRY_CATEGORIES.bolus.badge}>
            <Syringe class="mr-1 h-3.5 w-3.5" />
            {formatInsulinDisplay(bolusInsulin)}U{bolusType ? ` ${bolusType}` : ""}
          </Badge>
        {/if}
        {#if carbGrams != null}
          <Badge variant={ENTRY_CATEGORIES.carbs.badge}>
            {formatCarbDisplay(carbGrams)}g{carbName ? ` ${carbName}` : " carbs"}
          </Badge>
        {/if}
        {#if plainEntry}
          <Badge variant={ENTRY_CATEGORIES[plainEntry.kind].badge}>
            {entryCategoryName(plainEntry.kind)}
          </Badge>
        {/if}
      </Dialog.Title>
      <Dialog.Description>
        {time(timestamp, { seconds: true, timeZone: zone.current })}
        &mdash;
        {formatShortDate(timestamp, false, zone.current)}
        {#if treatmentSummary}
          <span class="block text-xs mt-1">{treatmentSummary}</span>
        {/if}
        {#if plainEntry}
          <span class="block mt-1 text-foreground">{entryLabel(plainEntry)}</span>
          {#if entryDetails(plainEntry)}
            <span class="block text-xs mt-1">{entryDetails(plainEntry)}</span>
          {/if}
        {/if}
        {#if extendedPartInBasal}
          <span class="block text-xs mt-1">{extendedPartInBasalText()}</span>
        {/if}
      </Dialog.Description>
    </Dialog.Header>

    <!-- Context row: IOB, COB, glucose, source -->
    {#if
      iob != null ||
      iobMissingSettings.length > 0 ||
      cob != null ||
      cobMissingSettings.length > 0 ||
      glucoseValue != null ||
      bolusSourceName ||
      carbSourceName ||
      plainSourceName
    }
      <div class="grid grid-cols-2 gap-x-4 gap-y-2 text-sm py-3">
        {#if glucoseValue != null}
          <span class="text-muted-foreground">BG at time</span>
          <span class="font-medium">
            {shownGlucose(glucoseValue, rangeSideOf(outsideSensorRange), glucoseUnits)}
            {#if !rangeSideOf(outsideSensorRange)}
              {bgLabel(glucoseUnits)}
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

        {#if plainSourceName ?? unifiedSourceName}
          <span class="text-muted-foreground">Source</span>
          <span class="font-medium">{plainSourceName ?? unifiedSourceName}</span>
        {:else}
          {#if bolusSourceName}
            <span class="text-muted-foreground">Bolus source</span>
            <span class="font-medium">{bolusSourceName}</span>
          {/if}
          {#if carbSourceName}
            <span class="text-muted-foreground">Carb source</span>
            <span class="font-medium">{carbSourceName}</span>
          {/if}
        {/if}
      </div>
    {/if}

    <!-- Decision audit section (conditional on bolus calculation) -->
    {#if bolusCalc}
      <div class="py-3">
        <p class="text-xs font-medium text-muted-foreground mb-2 uppercase tracking-wide">
          Decision audit
        </p>
        <div class="grid grid-cols-2 gap-x-4 gap-y-2 text-sm">
          {#if bolusCalc.bloodGlucoseInput != null}
            <span class="text-muted-foreground">BG input</span>
            <span class="font-medium">
              {bgText(bolusCalc.bloodGlucoseInput, glucoseUnits)}
              {bgLabel(glucoseUnits)}
              {#if bolusCalc.bloodGlucoseInputSource}
                <span class="text-xs text-muted-foreground">
                  ({bolusCalc.bloodGlucoseInputSource})
                </span>
              {/if}
            </span>
          {/if}

          {#if bolusCalc.carbInput != null}
            <span class="text-muted-foreground">Carb input</span>
            <span class="font-medium">{bolusCalc.carbInput} g</span>
          {/if}

          {#if bolusCalc.carbRatio != null}
            <span class="text-muted-foreground">ICR</span>
            <span class="font-medium">{formatInsulinToCarbRatio(bolusCalc.carbRatio)}</span>
          {/if}

          {#if bolusCalc.insulinRecommendation != null}
            <span class="text-muted-foreground">Recommended</span>
            <span class="font-medium">{bolusCalc.insulinRecommendation.toFixed(2)} U</span>
          {:else}
            {#if bolusCalc.insulinRecommendationForCarbs != null}
              <span class="text-muted-foreground">Recommended for carbs</span>
              <span class="font-medium">
                {bolusCalc.insulinRecommendationForCarbs.toFixed(2)} U
              </span>
            {/if}
            {#if bolusCalc.insulinRecommendationForCorrection != null}
              <span class="text-muted-foreground">Recommended for correction</span>
              <span class="font-medium">
                {bolusCalc.insulinRecommendationForCorrection.toFixed(2)} U
              </span>
            {/if}
          {/if}

          {#if bolusCalc.insulinProgrammed != null}
            <span class="text-muted-foreground">Programmed</span>
            <span class="font-medium">{bolusCalc.insulinProgrammed.toFixed(2)} U</span>
          {/if}

          {#if bolusCalc.insulinOnBoard != null}
            <span class="text-muted-foreground">IOB correction</span>
            <span class="font-medium">{bolusCalc.insulinOnBoard.toFixed(2)} U</span>
          {/if}

          {#if bolusCalc.calculationType}
            <span class="text-muted-foreground">Calculation type</span>
            <span>
              <Badge variant={calcTypeBadgeVariant}>
                {bolusCalc.calculationType}
              </Badge>
            </span>
          {/if}

          {#if bolusCalc.splitNow != null && bolusCalc.splitExt != null}
            <span class="text-muted-foreground">Split bolus</span>
            <span class="font-medium">
              {typedPercent(bolusCalc.splitNow)} now / {typedPercent(bolusCalc.splitExt)} ext
            </span>
          {/if}

          {#if bolusCalc.preBolus != null && bolusCalc.preBolus > 0}
            <span class="text-muted-foreground">Pre-bolus</span>
            <span class="font-medium">{bolusCalc.preBolus} min</span>
          {/if}
        </div>
      </div>
    {/if}

    {#if glucoseData}
      <InspectionChart
        {glucoseUnits}
        {glucoseData}
        centerTime={timestamp}
        predictionData={aps.predictionData}
        {thresholds}
        beforeMs={15 * 60 * 1000}
        afterMs={3 * 60 * 60 * 1000}
        label={chartLabel}
      />
    {/if}

    <!-- Related entries (conditional) -->
    {#if correlatedRecords && correlatedRecords.length > 0}
      <div class="py-3">
        <p class="text-xs font-medium text-muted-foreground mb-2 uppercase tracking-wide">
          Related entries
        </p>
        <div class="space-y-2">
          {#each correlatedRecords as record, i (record.data.id ?? `${record.data.mills}-${i}`)}
            {@const category = ENTRY_CATEGORIES[record.kind]}
            <Item variant="muted">
              <div class="flex-1">
                <div class="font-medium text-sm">
                  {entrySummary(record)}
                </div>
                <div class="text-xs text-muted-foreground">
                  {record.data.mills ? time(record.data.mills, { timeZone: zone.current }) : ""}
                </div>
              </div>
              <Badge variant={category.badge}>
                {entryCategoryName(record.kind)}
              </Badge>
            </Item>
          {/each}
        </div>
      </div>
    {/if}

    <InspectionFooter
      onNavigateGlucose={hasGlucoseContext ? onNavigateGlucose : undefined}
      onNavigateDelivery={hasDeliveryContext ? onNavigateDelivery : undefined}
      {onEditEntry}
      {onClose}
    />
  </Dialog.Content>
</Dialog.Root>
