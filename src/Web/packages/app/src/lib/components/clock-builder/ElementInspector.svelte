<script lang="ts">
  import { DashboardVisibility } from "@nocturne/api-client";
  import { isStringEnumMember } from "#lib/utils/type-guards.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import { Checkbox } from "#lib/components/ui/checkbox/index.js";
  import { Slider } from "#lib/components/ui/slider/index.js";
  import { Textarea } from "#lib/components/ui/textarea/index.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import { Separator } from "#lib/components/ui/separator/index.js";
  import * as Select from "#lib/components/ui/select/index.js";
  import X from "@lucide/svelte/icons/x";
  import Trash2 from "@lucide/svelte/icons/trash-2";
  import { ChartColorMode, PredictionDisplayMode, type ChartOptionsDto } from "#lib/api/index.js";
  import type {
    ClockChartConfig,
    ClockElement,
    ClockPartAccessDto,
    TrackerDefinitionDto,
  } from "#lib/api/index.js";
  import {
    canAdd,
    chartFlag,
    missingScopeFor,
    missingScopeReason,
  } from "#lib/components/clock/clock-face-data.svelte.js";
  import {
    elementInfo,
    TRACKER_SHOW_VALUES,
    TRACKER_CATEGORIES,
    WEB_ONLY_CHART_FEATURES,
    isChartFeatureKey,
    type InternalElement,
    isTextElement,
    isBackgroundChart,
    isShowOptionChecked,
    isCategoryChecked,
    getTrackerName,
    storedVisibility,
  } from "#lib/clock-builder/index.js";
  import {
    chartFeatureLabel,
    elementName,
    trackerShowLabel,
    visibilityLabel,
  } from "#lib/clock-builder/labels.svelte.js";
  import { trackerCategoryLabel } from "#lib/components/trackers/category-labels.svelte.js";
  import { plural } from "#lib/utils/plural.js";
  import { hoursText, minutesText } from "#lib/utils/count-phrases.svelte.js";
  import { colorModeLabel, predictionModeLabel } from "#lib/utils/chart-option-labels.svelte.js";
  import TextStyleControls from "./TextStyleControls.svelte";

  interface Props {
    element: InternalElement;
    trackerDefinitions: TrackerDefinitionDto[];
    /**
     * What the caller may add; a chart feature the caller cannot turn on is disabled with the
     * reason.
     */
    parts: ClockPartAccessDto[] | undefined;
    /**
     * The values the server offers for the hours and minutes below; none are offered until it
     * answers.
     */
    options: ChartOptionsDto | undefined;
    onClose: () => void;
    onRemove: () => void;
    onUpdateElement: (updates: Partial<ClockElement>) => void;
    onUpdateStyle: (styleUpdates: Record<string, unknown>) => void;
    onUpdateCustomStyle: (key: string, value: string) => void;
    onRemoveCustomStyle: (key: string) => void;
  }

  let {
    element,
    trackerDefinitions,
    parts,
    options,
    onClose,
    onRemove,
    onUpdateElement,
    onUpdateStyle,
    onUpdateCustomStyle,
    onRemoveCustomStyle,
  }: Props = $props();

  const uid = $props.id();
  const info = $derived(elementInfo(element.type));

  const chart = $derived({ ...options?.chartDefaults, ...element.chartConfig });
  const hours = $derived(element.hours || options?.defaultHours);
  const minutesAhead = $derived(element.minutesAhead || options?.defaultMinutesAhead);
  const chartFeatureKeys = $derived([
    ...(parts ?? []).flatMap((p) =>
      p.type === "chart" && p.feature && isChartFeatureKey(p.feature) ? [p.feature] : []
    ),
    ...WEB_ONLY_CHART_FEATURES,
  ]);
  const predictionsOn = $derived(
    chartFlag(element.chartConfig, "showPredictions") ??
      chartFlag(options?.chartDefaults, "showPredictions") ??
      false
  );

  function updateChart(updates: Partial<ClockChartConfig>) {
    onUpdateElement({ chartConfig: { ...element.chartConfig, ...updates } });
  }

  function toggleShowOption(currentShow: string[] | undefined, option: string) {
    const show = currentShow ?? [];
    const newShow = show.includes(option) ? show.filter((s) => s !== option) : [...show, option];
    onUpdateElement({ show: newShow });
  }

  function toggleCategory(currentCategories: string[] | undefined, category: string) {
    const categories = currentCategories ?? [];
    let newCategories: string[];
    if (categories.length === 0) {
      newCategories = TRACKER_CATEGORIES.filter((c) => c !== category);
    } else if (categories.includes(category)) {
      newCategories = categories.filter((c) => c !== category);
    } else {
      newCategories = [...categories, category];
    }
    if (newCategories.length === TRACKER_CATEGORIES.length) newCategories = [];
    onUpdateElement({ categories: newCategories });
  }
</script>

<div
  class="w-80 shrink-0 overflow-y-auto overflow-x-hidden border-l bg-muted/30 p-4 @max-2xl:max-h-[50dvh] @max-2xl:w-full @max-2xl:border-t @max-2xl:border-l-0"
>
  <div class="flex items-center justify-between">
    <Badge>{info ? elementName(info.type) : element.type}</Badge>
    <Button variant="ghost" size="icon-xs" onclick={onClose} aria-label="Close element settings">
      <X class="size-4" />
    </Button>
  </div>
  <p class="mt-1 text-xs text-muted-foreground">
    {#if isBackgroundChart(element)}
      On the canvas, use the Delete key to remove this element.
    {:else}
      On the canvas, use the arrow keys to move this element and the Delete key to remove it.
    {/if}
  </p>

  <div class="mt-4 space-y-4">
    {#if element.type === "sg" || element.type === "delta"}
      <div class="flex items-center justify-between">
        <Label for="{uid}-units">Show units</Label>
        <Checkbox
          id="{uid}-units"
          checked={element.showUnits !== false}
          onCheckedChange={(v: boolean) => onUpdateElement({ showUnits: !!v })}
        />
      </div>
    {/if}

    <!-- Hours option -->
    {#if info?.hasHoursOption && element.type !== "chart"}
      <div class="space-y-2">
        <Label for="{uid}-hours">Hours</Label>
        <Select.Root
          type="single"
          value={String(hours)}
          onValueChange={(v) => onUpdateElement({ hours: parseInt(v) })}
        >
          <Select.Trigger id="{uid}-hours">{#if hours !== undefined}{hours}h{/if}</Select.Trigger>
          <Select.Content>
            {#each options?.hours ?? [] as h (h)}
              <Select.Item value={String(h)}>
                {hoursText(h)}
              </Select.Item>
            {/each}
          </Select.Content>
        </Select.Root>
      </div>
    {/if}

    <!-- Minutes ahead option -->
    {#if info?.hasMinutesAheadOption}
      <div class="space-y-2">
        <Label for="{uid}-minutes">Minutes ahead</Label>
        <Select.Root
          type="single"
          value={String(minutesAhead)}
          onValueChange={(v) => onUpdateElement({ minutesAhead: parseInt(v) })}
        >
          <Select.Trigger id="{uid}-minutes">
            {#if minutesAhead !== undefined}{minutesAhead}m{/if}
          </Select.Trigger>
          <Select.Content>
            {#each options?.minutesAhead ?? [] as m (m)}
              <Select.Item value={String(m)}>{m} min</Select.Item>
            {/each}
          </Select.Content>
        </Select.Root>
      </div>
    {/if}

    <!-- Text content for text element -->
    {#if info?.hasTextOptions}
      <div class="space-y-2">
        <Label for="{uid}-text">Text</Label>
        <Textarea
          id="{uid}-text"
          value={element.text ?? ""}
          oninput={(e: Event & { currentTarget: HTMLTextAreaElement }) =>
            onUpdateElement({ text: e.currentTarget.value })
          }
          rows={2}
          placeholder="Enter text..."
        />
      </div>
    {/if}

    <!-- Single Tracker options -->
    {#if info?.hasTrackerOptions}
      <div class="space-y-4">
        <div class="space-y-2">
          <Label for="{uid}-tracker">Tracker</Label>
          <Select.Root
            type="single"
            value={element.definitionId ?? ""}
            onValueChange={(v) => onUpdateElement({ definitionId: v || undefined })}
          >
            <Select.Trigger id="{uid}-tracker">
              {element.definitionId
                ? (getTrackerName(element.definitionId, trackerDefinitions) ??
                  "This tracker no longer exists")
                : "Select a tracker"}
            </Select.Trigger>
            <Select.Content>
              {#each trackerDefinitions as def (def.id)}
                <Select.Item value={def.id ?? ""}>
                  {def.name}
                </Select.Item>
              {/each}
              {#if trackerDefinitions.length === 0}
                <Select.Item value="" disabled>No trackers defined</Select.Item>
              {/if}
            </Select.Content>
          </Select.Root>
        </div>
        <div class="space-y-2">
          <Label for="{uid}-threshold">Visibility threshold</Label>
          <Select.Root
            type="single"
            value={storedVisibility(element.visibilityThreshold)}
            onValueChange={(v) => onUpdateElement({ visibilityThreshold: v })}
          >
            <Select.Trigger id="{uid}-threshold">
              {visibilityLabel(storedVisibility(element.visibilityThreshold))}
            </Select.Trigger>
            <Select.Content>
              {#each Object.values(DashboardVisibility) as value (value)}
                <Select.Item {value}>{visibilityLabel(value)}</Select.Item>
              {/each}
            </Select.Content>
          </Select.Root>
        </div>
        <div class="space-y-2">
          <p id="{uid}-show" class="text-sm font-medium">Show</p>
          <div class="space-y-1" role="group" aria-labelledby="{uid}-show">
            {#each TRACKER_SHOW_VALUES as value (value)}
              <div class="flex items-center gap-2">
                <Checkbox
                  id="{uid}-show-{value}"
                  checked={isShowOptionChecked(element.show, value)}
                  onCheckedChange={() => toggleShowOption(element.show, value)}
                />
                <Label for="{uid}-show-{value}" variant="option">
                  {trackerShowLabel(value)}
                </Label>
              </div>
            {/each}
          </div>
        </div>
      </div>
    {/if}

    <!-- Multiple Trackers options -->
    {#if info?.hasTrackersOptions}
      <div class="space-y-4">
        <div class="space-y-2">
          <Label for="{uid}-threshold">Visibility threshold</Label>
          <Select.Root
            type="single"
            value={storedVisibility(element.visibilityThreshold)}
            onValueChange={(v) => onUpdateElement({ visibilityThreshold: v })}
          >
            <Select.Trigger id="{uid}-threshold">
              {visibilityLabel(storedVisibility(element.visibilityThreshold))}
            </Select.Trigger>
            <Select.Content>
              {#each Object.values(DashboardVisibility) as value (value)}
                <Select.Item {value}>{visibilityLabel(value)}</Select.Item>
              {/each}
            </Select.Content>
          </Select.Root>
        </div>
        <div class="space-y-2">
          <p id="{uid}-categories" class="text-sm font-medium">Categories</p>
          <p class="text-xs text-muted-foreground">
            {element.categories?.length
              ? plural(element.categories.length, ["# selected", "# selected"])
              : "All categories"}
          </p>
          <div class="grid grid-cols-2 gap-1" role="group" aria-labelledby="{uid}-categories">
            {#each TRACKER_CATEGORIES as cat (cat)}
              <div class="flex items-center gap-1">
                <Checkbox
                  id="{uid}-category-{cat}"
                  checked={isCategoryChecked(element.categories, cat)}
                  onCheckedChange={() => toggleCategory(element.categories, cat)}
                />
                <Label for="{uid}-category-{cat}" variant="option">
                  {trackerCategoryLabel(cat)}
                </Label>
              </div>
            {/each}
          </div>
        </div>
        <div class="space-y-2">
          <p id="{uid}-show" class="text-sm font-medium">Show</p>
          <div class="space-y-1" role="group" aria-labelledby="{uid}-show">
            {#each TRACKER_SHOW_VALUES as value (value)}
              <div class="flex items-center gap-2">
                <Checkbox
                  id="{uid}-show-{value}"
                  checked={isShowOptionChecked(element.show, value)}
                  onCheckedChange={() => toggleShowOption(element.show, value)}
                />
                <Label for="{uid}-show-{value}" variant="option">
                  {trackerShowLabel(value)}
                </Label>
              </div>
            {/each}
          </div>
        </div>
      </div>
    {/if}

    <!-- Chart element options -->
    {#if info?.hasChartOptions}
      <div class="space-y-4">
        <div class="flex items-center gap-2">
          <Checkbox
            id="{uid}-background"
            checked={element.chartConfig?.asBackground ?? false}
            onCheckedChange={(v: boolean) =>
              onUpdateElement({
                chartConfig: {
                  ...element.chartConfig,
                  asBackground: !!v,
                },
              })
            }
          />
          <Label for="{uid}-background">Use as background</Label>
        </div>

        {#if !element.chartConfig?.asBackground}
          <div class="space-y-2">
            <p class="text-sm font-medium" aria-hidden="true">Width: {element.width || 400}px</p>
            <Slider
              type="single"
              thumbLabels={["Width"]}
              value={element.width || 400}
              onValueChange={(v: number) => onUpdateElement({ width: v })}
              min={200}
              max={800}
              step={20}
            />
          </div>
          <div class="space-y-2">
            <p class="text-sm font-medium" aria-hidden="true">Height: {element.height || 200}px</p>
            <Slider
              type="single"
              thumbLabels={["Height"]}
              value={element.height || 200}
              onValueChange={(v: number) => onUpdateElement({ height: v })}
              min={100}
              max={500}
              step={20}
            />
          </div>
        {/if}

        <div class="space-y-2">
          <Label for="{uid}-hours">Hours</Label>
          <Select.Root
            type="single"
            value={String(hours)}
            onValueChange={(v) => onUpdateElement({ hours: parseInt(v) })}
          >
            <Select.Trigger id="{uid}-hours">{#if hours !== undefined}{hours}h{/if}</Select.Trigger>
            <Select.Content>
              {#each options?.hours ?? [] as h (h)}
                <Select.Item value={String(h)}>
                  {hoursText(h)}
                </Select.Item>
              {/each}
            </Select.Content>
          </Select.Root>
        </div>

        <Separator />

        <div class="space-y-2">
          <Label for="{uid}-line-color">Line color</Label>
          <div class="flex items-center gap-2">
            <Select.Root
              type="single"
              value={chart.lineColorMode}
              onValueChange={(v) => updateChart({ lineColorMode: v })}
            >
              <Select.Trigger id="{uid}-line-color" class="min-w-0 flex-1">
                {isStringEnumMember(ChartColorMode, chart.lineColorMode)
                  ? colorModeLabel(chart.lineColorMode)
                  : undefined}
              </Select.Trigger>
              <Select.Content>
                {#each Object.values(ChartColorMode) as mode (mode)}
                  <Select.Item value={mode}>{colorModeLabel(mode)}</Select.Item>
                {/each}
              </Select.Content>
            </Select.Root>
            {#if chart.lineColorMode === ChartColorMode.Single}
              <!-- eslint-disable-next-line no-restricted-syntax -- native colour picker -->
              <input
                type="color"
                aria-label="Single line color"
                value={chart.lineColor}
                oninput={(e) => updateChart({ lineColor: e.currentTarget.value })}
                class="h-9 w-12 shrink-0 cursor-pointer rounded border"
              />
            {/if}
          </div>
        </div>

        <Separator />

        <div class="space-y-2">
          <p id="{uid}-features" class="text-sm font-medium">Chart features</p>
          <div class="space-y-1" role="group" aria-labelledby="{uid}-features">
            {#each chartFeatureKeys as key (key)}
              {@const checked =
                chartFlag(element.chartConfig, key) ??
                chartFlag(options?.chartDefaults, key) ??
                false}
              {@const missing = parts ? missingScopeFor(parts, "chart", key) : null}
              <div class="flex items-start gap-2">
                <Checkbox
                  id="{uid}-{key}"
                  {checked}
                  disabled={!checked && !canAdd(parts, "chart", key)}
                  onCheckedChange={(v: boolean) =>
                    onUpdateElement({
                      chartConfig: {
                        ...element.chartConfig,
                        [key]: !!v,
                      },
                    })
                  }
                />
                <div>
                  <Label for="{uid}-{key}" variant="option">{chartFeatureLabel(key)}</Label>
                  {#if missing !== null && !checked}
                    <p class="text-xs text-muted-foreground">{missingScopeReason(missing)}</p>
                  {/if}
                </div>
              </div>
            {/each}
          </div>
        </div>

        {#if predictionsOn && chart.predictionMinutes !== undefined}
          <div class="space-y-2">
            <Label for="{uid}-prediction-range">Prediction range</Label>
            <Select.Root
              type="single"
              value={String(chart.predictionMinutes)}
              onValueChange={(v) => updateChart({ predictionMinutes: parseInt(v) })}
            >
              <Select.Trigger id="{uid}-prediction-range">
                {minutesText(chart.predictionMinutes)}
              </Select.Trigger>
              <Select.Content>
                {#each options?.predictionMinutes ?? [] as minutes (minutes)}
                  <Select.Item value={String(minutes)}>
                    {minutesText(minutes)}
                  </Select.Item>
                {/each}
              </Select.Content>
            </Select.Root>
          </div>
          <div class="space-y-2">
            <Label for="{uid}-prediction-style">Prediction style</Label>
            <Select.Root
              type="single"
              value={chart.predictionDisplayMode}
              onValueChange={(v) => updateChart({ predictionDisplayMode: v })}
            >
              <Select.Trigger id="{uid}-prediction-style">
                {isStringEnumMember(PredictionDisplayMode, chart.predictionDisplayMode)
                  ? predictionModeLabel(chart.predictionDisplayMode)
                  : undefined}
              </Select.Trigger>
              <Select.Content>
                {#each Object.values(PredictionDisplayMode) as mode (mode)}
                  <Select.Item value={mode}>
                    {predictionModeLabel(mode)}
                  </Select.Item>
                {/each}
              </Select.Content>
            </Select.Root>
          </div>
        {/if}
      </div>
    {/if}

    <!-- Unified text style controls for text-based elements -->
    {#if isTextElement(element.type ?? "") && element.type !== "chart"}
      <TextStyleControls
        {element}
        {onUpdateStyle}
        {onUpdateElement}
        {onUpdateCustomStyle}
        {onRemoveCustomStyle}
      />
    {/if}
  </div>

  <Separator class="my-4" />

  <Button variant="destructive" size="sm" onclick={onRemove} class="w-full">
    <Trash2 class="size-4" />
    Remove
  </Button>
</div>
