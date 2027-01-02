<script lang="ts">
  import { Tooltip, getChartContext } from "layerchart";
  import { cn } from "@nocturne/ui/utils";
  import { profileSpanName } from "./view/profile-activation.js";
  import { BasalDeliveryOrigin, ChartSpanKind } from "./enums.js";
  import {
    formatCarbDisplay,
    formatClockTime,
    formatInsulinDisplay,
    glucoseEdges,
    glucoseUnitLabel,
    glucoseText,
    typedPercent,
  } from "./format.js";
  import { getGlucoseChartContext } from "./context.svelte.js";
  import {
    bgCheckTooltipRow,
    fluidTooltipRow,
    glucoseTooltipRow,
    invalidReadingTooltipRow,
    noteTooltipRows,
    unsmoothedTooltipRow,
  } from "./tooltip-rows.js";
  import { isBasalAdjusted } from "./view/basal-presentation.js";
  import type { GlucosePoint } from "./view/chart-data-view.svelte.js";

  interface Props {
    /**
     * Optional extra rows rendered after the built-in tooltip items. Receives the hovered time so
     * callers (e.g. the alert replay simulator) can show events near that instant without forking
     * the tooltip.
     */
    tooltipExtras?: import("svelte").Snippet<[{ time: Date }]>;
    /** The address the time label links to; without it the label is plain text. */
    timeHref?: (time: Date | undefined) => string;
  }

  let { tooltipExtras, timeHref }: Props = $props();

  const ctx = getGlucoseChartContext();
  const chartCtx = getChartContext<GlucosePoint>();

  // Finders — bind the generic two-arg finders to their series data
  const findBasal = (time: Date) => ctx.view.finders.findBasalValue(ctx.view.basalData, time);
  const findIob = (time: Date) => ctx.view.finders.findSeriesValue(ctx.view.iobData, time);
  const findCob = (time: Date) => ctx.view.finders.findSeriesValue(ctx.view.cobData, time);

  // Single-arg finders from the view
  const {
    findNearbyBolus,
    findNearbyCarbs,
    findNearbyDeviceEvent,
    findActivePumpMode,
    findActiveOverride,
    findActiveTemporaryTarget,
    findActiveProfile,
    findActiveActivities,
    findActiveTempBasal,
    findActiveBasalDelivery,
    findNearbySystemEvent,
  } = ctx.view.finders;

  // Visibility (with defaults for when no legend is set)
  const showBolus = $derived(ctx.legend?.bolus ?? true);
  const showCarbs = $derived(ctx.legend?.carbs ?? true);
  const showDeviceEvents = $derived(ctx.legend?.deviceEvents ?? true);
  const showIob = $derived(ctx.legend?.iob ?? true);
  const showCob = $derived(ctx.legend?.cob ?? true);
  const showBasal = $derived(ctx.legend?.basal ?? true);
  const showPumpModes = $derived(ctx.legend?.pumpModes ?? true);
  const showOverrideSpans = $derived(ctx.legend?.overrideSpans ?? false);
  const showProfileSpans = $derived(ctx.legend?.profileSpans ?? false);
  const showActivitySpans = $derived(ctx.legend?.activitySpans ?? false);
  const showAlarms = $derived(ctx.legend?.alarms ?? true);

  /** As the therapy timeline writes a target: one value, or low–high. */
  const targetValue = (low: number, high: number) => {
    const range =
      high !== low
        ? glucoseEdges(low, high, ctx.glucoseUnits, ctx.format.locale)
        : glucoseText(low, ctx.glucoseUnits, ctx.format.locale);
    return `${range} ${glucoseUnitLabel(ctx.glucoseUnits)}`;
  };

  const staleBasalData = $derived(ctx.view.staleBasalData);
  const labels = $derived(ctx.labels);
  const time = (v: unknown) => (v instanceof Date ? formatClockTime(v, ctx.format) : String(v));
</script>

<Tooltip.Root
  context={chartCtx}
  class="border border-border rounded-lg shadow-xl text-xs z-50 print:hidden"
>
  {#snippet children({ data })}
    {@const activeBasal = findBasal(data.time)}
    {@const activeIob = findIob(data.time)}
    {@const activeCob = findCob(data.time)}
    {@const activePumpMode = findActivePumpMode(data.time)}
    {@const activeOverride = findActiveOverride(data.time)}
    {@const activeTemporaryTarget = findActiveTemporaryTarget(data.time)}
    {@const activeProfile = findActiveProfile(data.time)}
    {@const activeActivities = findActiveActivities(data.time)}
    {@const activeTempBasal = findActiveTempBasal(data.time)}
    {@const activeBasalDelivery = findActiveBasalDelivery(data.time)}
    {@const nearbyBolus = findNearbyBolus(data.time)}
    {@const nearbyCarbs = findNearbyCarbs(data.time)}
    {@const glucoseRow = glucoseTooltipRow(ctx, data)}
    {@const unsmoothedRow = unsmoothedTooltipRow(ctx, data)}
    {@const bgCheckRow = bgCheckTooltipRow(ctx, data.time)}
    {@const fluidRow = fluidTooltipRow(ctx, data.time)}
    {@const invalidRow = invalidReadingTooltipRow(ctx, data)}
    {@const nearbyDeviceEvent = findNearbyDeviceEvent(data.time)}
    {@const nearbySystemEvent = findNearbySystemEvent(data.time)}

    <Tooltip.Header
      value={data?.time}
      format={time}
      class="text-popover-foreground border-b border-border pb-1 mb-1 text-sm font-semibold"
    />
    <Tooltip.List>
      {#if glucoseRow}
        <Tooltip.Item
          label={glucoseRow.label}
          value={glucoseRow.value}
          color={glucoseRow.color}
          class="text-popover-foreground font-bold"
        />
      {/if}
      {#if unsmoothedRow}
        <Tooltip.Item
          label={unsmoothedRow.label}
          value={unsmoothedRow.value}
          color={unsmoothedRow.color}
        />
      {/if}
      {#if showBolus && nearbyBolus}
        <Tooltip.Item
          label={labels.bolus}
          value={labels.insulinAmount(formatInsulinDisplay(nearbyBolus.insulin ?? 0))}
          color="var(--insulin-bolus)"
          class="font-medium"
        />
        {#if showBasal && nearbyBolus.extendedPartInBasal}
          <div class="col-span-full max-w-56 whitespace-normal text-muted-foreground">
            {labels.extendedPartInBasal}
          </div>
        {/if}
      {/if}
      {#if showCarbs && nearbyCarbs}
        <Tooltip.Item
          label={labels.carbs}
          value={labels.carbAmount(formatCarbDisplay(nearbyCarbs.carbs ?? 0))}
          color="var(--carbs)"
          class="font-medium"
        />
      {/if}
      {#if bgCheckRow}
        <Tooltip.Item
          label={bgCheckRow.label}
          value={bgCheckRow.value}
          color={bgCheckRow.color}
          class="font-medium"
        />
      {/if}
      {#if fluidRow}
        <Tooltip.Item
          label={fluidRow.label}
          value={fluidRow.value}
          color={fluidRow.color}
          class="font-medium"
        />
      {/if}
      {#if invalidRow}
        <Tooltip.Item
          label={invalidRow.label}
          value={invalidRow.value}
          color={invalidRow.color}
          class="text-muted-foreground"
        />
      {/if}
      {#if showDeviceEvents && nearbyDeviceEvent}
        <Tooltip.Item
          label={nearbyDeviceEvent.eventType && labels.deviceEvent(nearbyDeviceEvent.eventType)}
          value={nearbyDeviceEvent.notes || ""}
          color={nearbyDeviceEvent.color}
          class="font-medium"
        />
      {/if}
      {#if showIob && activeIob?.value != null}
        <Tooltip.Item
          label={labels.iob}
          value={activeIob.value}
          format="decimal"
          color="var(--iob-basal)"
        />
        {#if activeIob.extendedBolusCountedWhole}
          <div class="col-span-full max-w-56 whitespace-normal text-muted-foreground">
            {labels.extendedBolus}: {labels.extendedBolusCountedWhole}
          </div>
        {/if}
      {/if}
      {#if showCob && activeCob?.value != null && activeCob.value > 0}
        <Tooltip.Item
          label={labels.cob}
          value={labels.carbAmount(activeCob.value.toFixed(0))}
          color="var(--carbs)"
        />
      {/if}
      {#if showBasal && (activeBasal || activeBasalDelivery || activeTempBasal)}
        {#if activeBasal?.origin === BasalDeliveryOrigin.Unknown}
          <Tooltip.Item
            label={labels.basal}
            value={labels.noBasalSchedule}
            color="var(--insulin-basal-unknown)"
          />
        {:else if activeBasal?.extendedBolusRate != null}
          <Tooltip.Item
            label={labels.extendedBolus}
            value={activeBasal.extendedBolusRate}
            format="decimal"
            color="var(--insulin-extended-bolus)"
          />
          {#if activeBasal.countedByBolus}
            <div class="col-span-full max-w-56 whitespace-normal text-muted-foreground">
              {labels.basalCountedByBolus(
                formatInsulinDisplay(activeBasal.countedByBolus.insulin),
                formatClockTime(activeBasal.countedByBolus.time, ctx.format)
              )}
            </div>
          {/if}
          <Tooltip.Item
            label={labels.basal}
            value={activeBasal.scheduledRate}
            format="decimal"
            color="var(--insulin-basal)"
          />
        {:else if activeBasal}
          {@const isAdjusted = isBasalAdjusted(
            activeBasal.origin,
            activeBasal.rate,
            activeBasal.scheduledRate
          )}
          {@const basalLabel =
            activeBasal.origin === BasalDeliveryOrigin.Suspended
              ? labels.suspended
              : isAdjusted
                ? activeBasal.origin === BasalDeliveryOrigin.Algorithm
                  ? labels.autoBasal
                  : labels.tempBasal
                : labels.basal}
          <Tooltip.Item
            label={basalLabel}
            value={activeBasal.rate}
            format="decimal"
            color={
              isAdjusted || activeBasal.origin === BasalDeliveryOrigin.Suspended
                ? "var(--insulin-temp-basal)"
                : "var(--insulin-basal)"
            }
            class={cn(
              staleBasalData && data.time >= staleBasalData.start ? "text-warning font-bold" : ""
            )}
          />
          {#if isAdjusted && activeBasal.scheduledRate != null}
            <Tooltip.Item
              label={labels.scheduled}
              value={activeBasal.scheduledRate}
              format="decimal"
              color="var(--muted-foreground)"
            />
          {/if}
        {:else if activeBasalDelivery}
          <!-- Fallback to delivery spans when basalSeries has no data -->
          {@const isAdjusted =
            activeBasalDelivery.origin === BasalDeliveryOrigin.Algorithm ||
            activeBasalDelivery.origin === BasalDeliveryOrigin.Manual ||
            activeBasalDelivery.origin === BasalDeliveryOrigin.ExtendedBolus}
          {@const basalLabel =
            activeBasalDelivery.origin === BasalDeliveryOrigin.Suspended
              ? labels.suspended
              : activeBasalDelivery.origin === BasalDeliveryOrigin.Algorithm
                ? labels.autoBasal
                : isAdjusted
                  ? labels.tempBasal
                  : labels.basal}
          <Tooltip.Item
            label={basalLabel}
            value={activeBasalDelivery.rate ?? 0}
            format="decimal"
            color={
              isAdjusted || activeBasalDelivery.origin === BasalDeliveryOrigin.Suspended
                ? "var(--insulin-temp-basal)"
                : "var(--insulin-basal)"
            }
            class={cn(
              staleBasalData && data.time >= staleBasalData.start ? "text-warning font-bold" : ""
            )}
          />
        {:else if activeTempBasal && activeTempBasal.rate != null}
          <Tooltip.Item
            label={labels.tempBasal}
            value={activeTempBasal.rate}
            format="decimal"
            color="var(--insulin-temp-basal)"
          />
        {/if}
        {#if activeTempBasal?.percent != null}
          <!-- With no known rate the basal above is the schedule's, which the percentage does not describe. -->
          <Tooltip.Item
            label={activeTempBasal.rate != null ? labels.percent : labels.tempBasal}
            value={typedPercent(activeTempBasal.percent, ctx.format.locale)}
            color="var(--muted-foreground)"
          />
        {/if}
      {/if}
      {#if showPumpModes && activePumpMode}
        <Tooltip.Item
          label={labels.pumpMode}
          value={activePumpMode.state && labels.spanState(activePumpMode.state)}
          color={activePumpMode.color}
          class="font-medium"
        />
      {/if}
      {#if activeTemporaryTarget}
        {@const value = targetValue(activeTemporaryTarget.low, activeTemporaryTarget.high)}
        <Tooltip.Item
          label={labels.temporaryTarget}
          value={
            activeTemporaryTarget.reason ? `${value} · ${activeTemporaryTarget.reason}` : value
          }
          color="var(--foreground)"
          class="font-medium"
        />
      {/if}
      {#if showOverrideSpans && activeOverride}
        <Tooltip.Item
          label={labels.override}
          value={activeOverride.state && labels.spanState(activeOverride.state)}
          color={activeOverride.color}
          class="font-medium"
        />
      {/if}
      {#if showProfileSpans && activeProfile}
        <Tooltip.Item
          label={labels.profile}
          value={profileSpanName(activeProfile, ctx.format.locale)}
          color={activeProfile.color}
        />
      {/if}
      {#if showActivitySpans}
        {#each activeActivities as activity (activity.id)}
          <Tooltip.Item
            label={
              activity.kind === ChartSpanKind.Sleep
                ? labels.sleep
                : activity.category && labels.spanCategory(activity.category)
            }
            value={activity.state && labels.spanState(activity.state)}
            color={activity.color}
            class="font-medium"
          />
        {/each}
      {/if}
      {#if showAlarms && nearbySystemEvent}
        <Tooltip.Item
          label={nearbySystemEvent.eventType && labels.systemEvent(nearbySystemEvent.eventType)}
          value={nearbySystemEvent.description || nearbySystemEvent.code || ""}
          color={nearbySystemEvent.color}
          class="font-medium"
        />
      {/if}
      {#each noteTooltipRows(ctx, data.time) as note (note.id)}
        <Tooltip.Item
          label={note.label}
          value={note.value}
          color={note.color}
          classes={{
            label: "max-w-32 whitespace-normal wrap-anywhere",
            value: "max-w-56 whitespace-normal wrap-anywhere line-clamp-6",
          }}
        />
      {/each}
      {@render tooltipExtras?.({ time: data.time })}
    </Tooltip.List>
  {/snippet}
</Tooltip.Root>

<!--
  Time axis tooltip. Its link must be reachable from the plot: the box touches the plot's edge, because a
  pointer in a gap between them closes the tooltip, and it stays out of the portal, because an open dialog
  turns off the pointer everywhere outside itself.
-->
<Tooltip.Root
  x="data"
  y={chartCtx.height + chartCtx.padding.top}
  yOffset={0}
  anchor="top"
  variant="none"
  portal={timeHref === undefined}
  pointerEvents={timeHref !== undefined}
  class="text-sm font-semibold leading-3 px-2 py-1 rounded-sm whitespace-nowrap bg-background print:hidden"
>
  {#snippet children({ data })}
    {#if timeHref}
      <!-- eslint-disable-next-line svelte/no-navigation-without-resolve -- the host's own address, resolved by it -->
      <a href={timeHref(data?.time)} class="underline underline-offset-2">{time(data?.time)}</a>
    {:else}
      {time(data?.time)}
    {/if}
  {/snippet}
</Tooltip.Root>
