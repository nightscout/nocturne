<script lang="ts">
  import { Button } from "#lib/components/ui/button/index.js";
  import * as DropdownMenu from "#lib/components/ui/dropdown-menu/index.js";
  import X from "@lucide/svelte/icons/x";
  import Ban from "@lucide/svelte/icons/ban";
  import Brackets from "@lucide/svelte/icons/brackets";
  import Timer from "@lucide/svelte/icons/timer";
  import GlassWater from "@lucide/svelte/icons/glass-water";
  import MoreHorizontal from "@lucide/svelte/icons/ellipsis";
  import Trash2 from "@lucide/svelte/icons/trash-2";
  import ArrowUp from "@lucide/svelte/icons/arrow-up";
  import ArrowDown from "@lucide/svelte/icons/arrow-down";
  import Droplet from "@lucide/svelte/icons/droplet";
  import TrendingUp from "@lucide/svelte/icons/trending-up";
  import Syringe from "@lucide/svelte/icons/syringe";
  import Apple from "@lucide/svelte/icons/apple";
  import Clock from "@lucide/svelte/icons/clock";
  import AlertTriangle from "@lucide/svelte/icons/triangle-alert";
  import Battery from "@lucide/svelte/icons/battery";
  import BatteryLow from "@lucide/svelte/icons/battery-low";
  import Smartphone from "@lucide/svelte/icons/smartphone";
  import Fuel from "@lucide/svelte/icons/fuel";
  import RotateCcw from "@lucide/svelte/icons/rotate-ccw";
  import WifiOff from "@lucide/svelte/icons/wifi-off";
  import PauseCircle from "@lucide/svelte/icons/circle-pause";
  import Wand2 from "@lucide/svelte/icons/wand-sparkles";
  import ChartLine from "@lucide/svelte/icons/chart-line";
  import Activity from "@lucide/svelte/icons/activity";
  import Bell from "@lucide/svelte/icons/bell";
  import BellOff from "@lucide/svelte/icons/bell-off";
  import CalendarClock from "@lucide/svelte/icons/calendar-clock";
  import CalendarDays from "@lucide/svelte/icons/calendar-days";
  import Moon from "@lucide/svelte/icons/moon";
  import type { ConditionNode, RulePurpose } from "./types";
  import {
    isTrendBucket,
    marginedPayload,
    marginPayload,
    curveChoice,
    setCurveChoice,
    clearCurveChoice,
    toAlertConditionType,
    type TrendBucket,
  } from "./types";
  import Ruler from "@lucide/svelte/icons/ruler";
  import ChartSpline from "@lucide/svelte/icons/chart-spline";
  import { Direction } from "#lib/api/index.js";
  import { getDirectionInfo } from "#lib/utils/direction-info.svelte.js";
  import ConditionNumberInput from "./ConditionNumberInput.svelte";
  import RuleBuilder from "./RuleBuilder.svelte";
  import RuleBuilderLeafEditor from "./RuleBuilderLeafEditor.svelte";
  import { FACT_GROUP_COLOURS, getFact, type LucideIconName } from "./factCatalog";
  import { factLabel } from "./factText.svelte";
  import { summarizeCondition } from "./summarizeCondition.svelte";
  import { conditionLabel } from "./conditionLabel.svelte";
  import {
    eyebrow,
    moveChild,
    removeChild,
    rowLeafKind,
    rowLeafNode,
    rowWrappers,
    waitsOnFiring,
    suggestAlertStates,
    unwrapChild,
    wrapChild,
  } from "./ruleTree";
  import { drag } from "./dragState.svelte";
  import GripVertical from "@lucide/svelte/icons/grip-vertical";

  interface AvailableRule {
    id: string;
    name: string;
  }

  interface Props {
    parent: ConditionNode;
    index: number;
    availableRules?: AvailableRule[];
    /**
     * Tracked at RuleBuilder scope; passed in so every row in a group reacts to the same shift
     * state.
     */
    shiftHeld: boolean;
    purpose: RulePurpose;
    /** A group above this row is inside "for at least". */
    underSustained?: boolean;
    /** The groups above this row put it under an odd number of NOTs. */
    negated?: boolean;
    alertsThroughDnd: boolean;
  }

  let {
    parent,
    index,
    availableRules = [],
    shiftHeld,
    purpose,
    underSustained = false,
    negated = false,
    alertsThroughDnd,
  }: Props = $props();

  let child = $derived(parent.composite!.conditions[index]);
  let operator = $derived(parent.composite!.operator);

  const ICONS: Record<LucideIconName, typeof Droplet> = {
    droplet: Droplet,
    "trending-up": TrendingUp,
    syringe: Syringe,
    apple: Apple,
    clock: Clock,
    "alert-triangle": AlertTriangle,
    battery: Battery,
    "battery-low": BatteryLow,
    smartphone: Smartphone,
    fuel: Fuel,
    "rotate-ccw": RotateCcw,
    "wifi-off": WifiOff,
    "pause-circle": PauseCircle,
    "wand-2": Wand2,
    "chart-line": ChartLine,
    activity: Activity,
    bell: Bell,
    "bell-off": BellOff,
    "calendar-clock": CalendarClock,
    "calendar-days": CalendarDays,
    moon: Moon,
    timer: Timer,
    "glass-water": GlassWater,
  };

  // Map the alert builder's trend buckets to the shared `Direction` enum so
  // the row icon matches whatever `getDirectionInfo` renders elsewhere
  // (dashboard, command palette, etc.) — single source of truth for "how does
  // a falling trend look".
  const TREND_DIRECTIONS: Record<TrendBucket, Direction> = {
    falling_fast: Direction.DoubleDown,
    falling: Direction.SingleDown,
    flat: Direction.Flat,
    rising: Direction.SingleUp,
    rising_fast: Direction.DoubleUp,
  };

  function trendIconFor(c: ConditionNode): typeof TrendingUp | null {
    const leaf = rowLeafNode(c);
    if (leaf.type !== "trend" || !leaf.trend) return null;
    const bucket = leaf.trend.bucket ?? "falling";
    if (!isTrendBucket(bucket)) return TrendingUp;
    return getDirectionInfo(TREND_DIRECTIONS[bucket]).icon ?? TrendingUp;
  }

  let leafKind = $derived(rowLeafKind(child));
  let fact = $derived(leafKind ? getFact(leafKind) : undefined);
  let colours = $derived(fact ? FACT_GROUP_COLOURS[fact.group] : null);
  let TrendIcon = $derived(trendIconFor(child));
  let Icon = $derived(TrendIcon ?? (fact ? ICONS[fact.icon] : null));
  let inner = $derived(rowLeafNode(child));
  let wrappers = $derived(rowWrappers(child));
  let isSustained = $derived(wrappers.some((w) => w.type === "sustained"));
  let isNegated = $derived(
    wrappers.filter((w) => w.type === "not").length % 2 === 1 ? !negated : negated
  );
  let refusesMargin = $derived(underSustained || isSustained);
  let margined = $derived(marginedPayload(inner, purpose, refusesMargin));
  let stored = $derived(marginPayload(inner));
  let chosenCurve = $derived(
    inner.type === "predicted" && inner.predicted ? curveChoice(inner.predicted) : undefined
  );
  let label = $derived(eyebrow(index, operator));
  let isFirst = $derived(index === 0);
  let isLast = $derived(index === parent.composite!.conditions.length - 1);

  // Drag-and-drop wiring. Rows are draggable as a whole; a thin "above-this-
  // row" zone reorders within the same group, while dropping anywhere on a
  // group row inserts the moving node into that group at the end.
  let rowKey = $derived(`${parent._uid ?? "root"}:${index}`);
  let isDragSource = $derived(drag.source?.parent === parent && drag.source.index === index);
  let isOverAbove = $derived(drag.overKey === `above:${rowKey}`);
  let isOverGroup = $derived(
    inner.type === "composite" && drag.overKey === `into:${inner._uid ?? ""}`
  );

  function negate(): void {
    wrapChild(parent, index, "not");
    suggest();
  }

  function unwrap(): void {
    const wasNot = child.type === "not";
    unwrapChild(parent, index);
    if (wasNot) suggest();
  }

  function suggest(): void {
    if (purpose === "notify") suggestAlertStates(parent.composite!.conditions[index], negated);
  }

  function startDrag(e: DragEvent): void {
    // The group around this row is draggable too, and would take the drag over.
    e.stopPropagation();
    if (!e.dataTransfer) return;
    e.dataTransfer.effectAllowed = "move";
    // Some browsers refuse to start a drag without payload data.
    e.dataTransfer.setData("text/plain", "alert-condition");
    drag.begin(parent, index);
  }

  // Each place keeps the event, or the group around it would mark itself instead.
  function onDragOverAbove(e: DragEvent): void {
    if (!drag.source) return;
    e.preventDefault();
    e.stopPropagation();
    if (e.dataTransfer) e.dataTransfer.dropEffect = "move";
    drag.overKey = `above:${rowKey}`;
  }

  function onDropAbove(e: DragEvent): void {
    e.preventDefault();
    e.stopPropagation();
    drag.dropInto(parent, index);
  }

  function onDragOverGroup(e: DragEvent): void {
    if (!drag.source) return;
    if (inner.type !== "composite" || !inner.composite) return;
    if (drag.containsSource(child)) return;
    e.preventDefault();
    e.stopPropagation();
    if (e.dataTransfer) e.dataTransfer.dropEffect = "move";
    drag.overKey = `into:${inner._uid ?? ""}`;
  }

  function onDropGroup(e: DragEvent): void {
    if (inner.type !== "composite" || !inner.composite) return;
    if (drag.containsSource(child)) return;
    e.preventDefault();
    e.stopPropagation();
    drag.dropInto(inner, inner.composite.conditions.length);
  }
</script>

{#snippet notBadges()}
  {#each wrappers as wrapper (wrapper)}
    {#if wrapper.type === "not"}
      <span
        class="rounded bg-muted px-1.5 py-0.5 text-2xs font-semibold uppercase tracking-wide text-muted-foreground"
      >
        NOT
      </span>
    {/if}
  {/each}
{/snippet}

{#snippet durations()}
  {#each wrappers as wrapper (wrapper)}
    {#if wrapper.sustained}
      {@const sustained = wrapper.sustained}
      <div class="flex shrink-0 items-center gap-2">
        <span class="text-xs text-muted-foreground">for at least</span>
        <ConditionNumberInput
          label="Minutes"
          min={1}
          testid="alert-sustained-minutes"
          value={sustained.minutes ?? 15}
          onChange={(entered) => {
            if (Number.isInteger(entered) && entered >= 1) sustained.minutes = entered;
          }}
        />
        <span class="text-xs text-muted-foreground">min</span>
      </div>
    {/if}
  {/each}
{/snippet}

<!-- "NOT for 10 minutes" and "for 10 minutes NOT" have the same fields but are not the same. -->
{#snippet inWords()}
  {#if wrappers.length > 1}
    <p class="w-full text-xs text-muted-foreground" data-testid="alert-row-in-words">
      {summarizeCondition(child, {
        resolveAlertName: (id) => availableRules.find((r) => r.id === id)?.name,
      })}
    </p>
  {/if}
{/snippet}

{#snippet wrapItems()}
  {#if !isSustained}
    <DropdownMenu.Item onclick={() => wrapChild(parent, index, "sustained")}>
      <Timer class="h-4 w-4 mr-2" /> Add “for at least”
    </DropdownMenu.Item>
  {/if}
  <DropdownMenu.Item onclick={negate}>
    <Ban class="h-4 w-4 mr-2" /> Make it the opposite (NOT)
  </DropdownMenu.Item>
{/snippet}

{#snippet unwrapItem()}
  {#if wrappers.length > 0}
    <DropdownMenu.Item onclick={unwrap}>
      {child.type === "not" ? "Remove NOT" : "Remove “for at least”"}
    </DropdownMenu.Item>
  {/if}
{/snippet}

<div class="relative">
  <!-- Drop zone above the row: reorders within the same group. -->
  <div
    role="presentation"
    class="absolute -top-1 left-0 right-0 h-2 z-10"
    class:pointer-events-none={!drag.source || isDragSource}
    ondragover={onDragOverAbove}
    ondragleave={() => {
      if (drag.overKey === `above:${rowKey}`) drag.overKey = null;
    }}
    ondrop={onDropAbove}
  ></div>
  {#if isOverAbove}
    <div
      class="absolute -top-px left-0 right-0 h-0.5 bg-primary forced-colors:bg-system-text rounded-full pointer-events-none z-10"
      aria-hidden="true"
    ></div>
  {/if}
  {#if inner.type === "composite"}
    <!-- Nested group: indented IFTTT block with eyebrow + actions row above -->
    <div
      role="group"
      data-testid="alert-condition-group"
      class="rounded-md border bg-background p-2 space-y-2 transition-colors {isOverGroup
        ? 'ring-2 ring-primary drop-mark'
        : ''}"
      class:opacity-50={isDragSource}
      draggable="true"
      ondragstart={startDrag}
      ondragend={() => drag.end()}
      ondragover={onDragOverGroup}
      ondragleave={(e) => {
        // Only clear when leaving the element itself, not when crossing into a
        // descendant — relatedTarget being null or outside this element marks
        // the real exit.
        const next = e.relatedTarget;
        if (!(next instanceof Node) || !e.currentTarget.contains(next)) {
          if (drag.overKey === `into:${inner._uid ?? ""}`) drag.overKey = null;
        }
      }}
      ondrop={onDropGroup}
    >
      <div class="flex flex-wrap items-center gap-2">
        <!-- eslint-disable-next-line no-restricted-syntax -- drag handle, not a focusable action -->
        <button
          type="button"
          class="grid size-6 shrink-0 cursor-grab place-items-center text-muted-foreground hover:text-foreground"
          aria-label="Drag to reorder"
          tabindex="-1"
        >
          <GripVertical class="h-3.5 w-3.5" />
        </button>
        <span
          class="w-12 shrink-0 text-2xs font-semibold uppercase tracking-wider text-muted-foreground"
        >
          {label}
        </span>
        {@render notBadges()}
        <div class="min-w-[min(100%,18rem)] flex-1">
          <RuleBuilder
            bind:node={() => inner, () => {}}
            {availableRules}
            {purpose}
            underSustained={refusesMargin}
            negated={isNegated}
            {alertsThroughDnd}
            nested
          />
        </div>
        {@render durations()}
        <DropdownMenu.Root>
          <DropdownMenu.Trigger>
            {#snippet child({ props }: { props: Record<string, unknown> })}
              <Button
                {...props}
                variant="ghost"
                size="icon-sm"
                class="shrink-0"
                aria-label="Group actions"
              >
                <MoreHorizontal class="h-4 w-4" />
              </Button>
            {/snippet}
          </DropdownMenu.Trigger>
          <DropdownMenu.Content align="end">
            {@render wrapItems()}
            {@render unwrapItem()}
            {#if child.composite?.conditions.length === 1}
              <DropdownMenu.Item onclick={() => unwrapChild(parent, index)}>
                Remove the group and keep its condition
              </DropdownMenu.Item>
            {/if}
            {#if !isFirst || !isLast}
              <DropdownMenu.Separator />
              <DropdownMenu.Item disabled={isFirst} onclick={() => moveChild(parent, index, -1)}>
                <ArrowUp class="h-4 w-4 mr-2" /> Move up
              </DropdownMenu.Item>
              <DropdownMenu.Item disabled={isLast} onclick={() => moveChild(parent, index, 1)}>
                <ArrowDown class="h-4 w-4 mr-2" /> Move down
              </DropdownMenu.Item>
            {/if}
            <DropdownMenu.Separator />
            <DropdownMenu.Item onclick={() => removeChild(parent, index)}>
              <X class="h-4 w-4 mr-2" /> Remove group
            </DropdownMenu.Item>
          </DropdownMenu.Content>
        </DropdownMenu.Root>
        {@render inWords()}
      </div>
    </div>
  {:else}
    <!-- Leaf row (possibly wrapped in NOT/SUSTAINED) -->
    <div
      role="listitem"
      data-testid="alert-condition-row"
      class="group/row flex flex-wrap items-center gap-2 rounded-md border bg-background px-2 py-1.5 transition-opacity"
      class:opacity-50={isDragSource}
      draggable="true"
      ondragstart={startDrag}
      ondragend={() => drag.end()}
    >
      <!-- eslint-disable-next-line no-restricted-syntax -- drag handle, not a focusable action -->
      <button
        type="button"
        class="grid size-6 shrink-0 cursor-grab place-items-center text-muted-foreground hover:text-foreground"
        aria-label="Drag to reorder"
        tabindex="-1"
      >
        <GripVertical class="h-3.5 w-3.5" />
      </button>
      <span
        class="w-12 shrink-0 text-2xs font-semibold uppercase tracking-wider text-muted-foreground"
      >
        {label}
      </span>
      {#if Icon && colours}
        <span
          class="grid h-6 w-6 shrink-0 place-items-center rounded {colours.bg} {colours.fg}"
          aria-hidden="true"
        >
          <Icon class="h-3.5 w-3.5" />
        </span>
      {/if}
      {@render notBadges()}
      <span class="text-sm font-medium shrink-0">
        {leafKind ? factLabel(leafKind) : conditionLabel(toAlertConditionType(child.type))}
      </span>
      <RuleBuilderLeafEditor
        node={inner}
        {availableRules}
        {purpose}
        underSustained={refusesMargin}
      />
      {@render durations()}
      {#if purpose === "notify" && alertsThroughDnd && waitsOnFiring(child, negated)}
        <p class="basis-full text-xs text-status-warning" data-testid="alert-waits-on-firing">
          An alert that Do Not Disturb silences is still firing. This alert then stays quiet too. To
          prevent this, select "Delivered".
        </p>
      {/if}
      <span class="flex-1"></span>
      {#if shiftHeld}
        <Button
          type="button"
          variant="ghost-destructive"
          size="icon-sm"
          class="shrink-0 hidden group-hover/row:inline-flex"
          aria-label="Remove condition (hold shift and select)"
          onclick={() => removeChild(parent, index)}
        >
          <Trash2 class="h-4 w-4" />
        </Button>
      {/if}
      <DropdownMenu.Root>
        <DropdownMenu.Trigger>
          {#snippet child({ props }: { props: Record<string, unknown> })}
            <Button
              {...props}
              variant="ghost"
              size="icon-sm"
              class="shrink-0"
              aria-label="Condition actions"
              data-testid="alert-row-actions"
            >
              <MoreHorizontal class="h-4 w-4" />
            </Button>
          {/snippet}
        </DropdownMenu.Trigger>
        <DropdownMenu.Content align="end" data-testid="alert-row-actions-menu">
          {@render wrapItems()}
          {#if inner.type === "predicted" && inner.predicted && !curveChoice(inner.predicted)}
            {@const predicted = inner.predicted}
            <DropdownMenu.Item onclick={() => setCurveChoice(predicted, "curve")}>
              <ChartSpline class="h-4 w-4 mr-2" /> Choose a forecast curve
            </DropdownMenu.Item>
          {/if}
          {#if margined && margined.clear_margin == null}
            <DropdownMenu.Item
              onclick={() => {
                if (margined) margined.clear_margin = 0;
              }}
            >
              <Ruler class="h-4 w-4 mr-2" /> Add a clear margin
            </DropdownMenu.Item>
          {/if}
          <DropdownMenu.Item onclick={() => wrapChild(parent, index, "and")}>
            <Brackets class="h-4 w-4 mr-2" /> Put in an “all of” group
          </DropdownMenu.Item>
          <DropdownMenu.Item onclick={() => wrapChild(parent, index, "or")}>
            <Brackets class="h-4 w-4 mr-2" /> Put in an “any of” group
          </DropdownMenu.Item>
          {#if wrappers.length > 0 || stored?.clear_margin != null || chosenCurve}
            <DropdownMenu.Separator />
          {/if}
          {#if chosenCurve && inner.predicted}
            {@const predicted = inner.predicted}
            <DropdownMenu.Item onclick={() => clearCurveChoice(predicted)}>
              Use the default forecast
            </DropdownMenu.Item>
          {/if}
          {@render unwrapItem()}
          {#if stored?.clear_margin != null}
            <DropdownMenu.Item
              onclick={() => {
                if (stored) stored.clear_margin = undefined;
              }}
            >
              Remove the clear margin
            </DropdownMenu.Item>
          {/if}
          {#if !isFirst || !isLast}
            <DropdownMenu.Separator />
            <DropdownMenu.Item disabled={isFirst} onclick={() => moveChild(parent, index, -1)}>
              <ArrowUp class="h-4 w-4 mr-2" /> Move up
            </DropdownMenu.Item>
            <DropdownMenu.Item disabled={isLast} onclick={() => moveChild(parent, index, 1)}>
              <ArrowDown class="h-4 w-4 mr-2" /> Move down
            </DropdownMenu.Item>
          {/if}
          <DropdownMenu.Separator />
          <DropdownMenu.Item onclick={() => removeChild(parent, index)}>
            <X class="h-4 w-4 mr-2" /> Remove
          </DropdownMenu.Item>
        </DropdownMenu.Content>
      </DropdownMenu.Root>
      {@render inWords()}
    </div>
  {/if}
</div>
