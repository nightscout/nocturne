<script lang="ts">
  import type { Icon } from "@lucide/svelte";
  import type { Snippet } from "svelte";
  import {
    Card,
    CardContent,
    CardDescription,
    CardHeader,
    CardTitle,
  } from "#lib/components/ui/card/index.js";
  import * as Table from "#lib/components/ui/table/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import Plus from "@lucide/svelte/icons/plus";
  import Trash2 from "@lucide/svelte/icons/trash-2";
  import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";
  import { MGDL_PER_MMOL } from "@nocturne/ui/glucose";

  interface ScheduleEntry {
    time?: string;
    value?: number;
    low?: number;
    high?: number;
  }

  interface Props {
    title: string;
    description?: string;
    icon?: typeof Icon;
    iconClass?: string;
    unit: string;
    entries: ScheduleEntry[];
    /** Source units for glucose-aware conversion. Omit for non-glucose schedules. */
    sourceUnits?: string;
    /** When provided, enables edit mode. Called with updated entries on every change. */
    onchange?: (entries: ScheduleEntry[]) => void;
    /** Numeric input constraints (edit mode only) */
    step?: number;
    min?: number;
    /** Low/high columns even while every entry is still blank (edit mode only). */
    range?: boolean;
    /** A note shown under a value that looks wrong (edit mode only). */
    warning?: (value: number) => string | undefined;
    /** Rendered on the right of the read-mode card header (e.g. an Edit button) */
    actions?: Snippet;
  }

  let {
    title,
    description,
    icon,
    iconClass = "text-primary",
    unit,
    entries,
    sourceUnits,
    onchange,
    step = 0.1,
    min = 0,
    range,
    warning,
    actions,
  }: Props = $props();

  /** Whether this is a range schedule (has low/high) vs single-value */
  let isRange = $derived(range ?? entries.some((e) => e.low !== undefined || e.high !== undefined));

  /** Whether editing is enabled */
  let editable = $derived(!!onchange);

  /** Determine if unit conversion is needed (read-only mode only) */
  let needsConversion = $derived.by(() => {
    if (editable || !sourceUnits) return false;
    const src = normalizeUnit(sourceUnits);
    const dst = normalizeUnit(glucoseUnits.current);
    return src !== dst;
  });

  function normalizeUnit(u: string): "mgdl" | "mmol" {
    const lower = u.toLowerCase().replace(/[^a-z]/g, "");
    if (lower.includes("mmol")) return "mmol";
    return "mgdl";
  }

  function convertValue(value: number | undefined): number | undefined {
    if (value === undefined || value === null) return undefined;

    if (!sourceUnits) return value;

    const src = normalizeUnit(sourceUnits);
    const dst = normalizeUnit(glucoseUnits.current);

    if (src === dst) {
      return dst === "mmol" ? Math.round(value * 10) / 10 : Math.round(value);
    }

    if (src === "mgdl" && dst === "mmol") {
      return Math.round((value / MGDL_PER_MMOL) * 10) / 10;
    }

    if (src === "mmol" && dst === "mgdl") {
      return Math.round(value * MGDL_PER_MMOL);
    }

    return value;
  }

  /** Display value: convert in read-only mode, raw in edit mode */
  function displayValue(value: number | undefined): string {
    if (value === undefined || value === null) return "\u2013";
    if (editable) return String(value);
    if (needsConversion) {
      const converted = convertValue(value);
      return converted !== undefined ? String(converted) : "\u2013";
    }
    return String(value);
  }

  // --- Edit mode helpers ---

  function cloneEntries(): ScheduleEntry[] {
    return JSON.parse(JSON.stringify(entries));
  }

  function addEntry() {
    if (!onchange) return;
    const updated = cloneEntries();
    updated.push({ time: "12:00" });
    onchange(updated);
  }

  function removeEntry(index: number) {
    if (!onchange) return;
    const updated = cloneEntries();
    if (updated.length <= 1) return; // minimum one entry
    updated.splice(index, 1);
    onchange(updated);
  }

  /** A cleared field is blank, not zero. */
  function inputNumber(e: Event & { currentTarget: HTMLInputElement }): number | undefined {
    return e.currentTarget.value === "" ? undefined : Number(e.currentTarget.value);
  }

  function updateEntryTime(index: number, time: string) {
    if (!onchange) return;
    const updated = cloneEntries();
    if (updated[index]) {
      updated[index].time = time;
      onchange(updated);
    }
  }

  function updateEntryValue(index: number, value: number | undefined) {
    if (!onchange) return;
    const updated = cloneEntries();
    if (updated[index]) {
      updated[index].value = value;
      onchange(updated);
    }
  }

  function updateEntryLow(index: number, value: number | undefined) {
    if (!onchange) return;
    const updated = cloneEntries();
    if (updated[index]) {
      updated[index].low = value;
      onchange(updated);
    }
  }

  function updateEntryHigh(index: number, value: number | undefined) {
    if (!onchange) return;
    const updated = cloneEntries();
    if (updated[index]) {
      updated[index].high = value;
      onchange(updated);
    }
  }
</script>

{#snippet numberField(
  value: number | undefined,
  label: string,
  set: (value: number | undefined) => void,
  prefix?: string
)}
  {@const note = value === undefined ? undefined : warning?.(value)}
  <div class="flex flex-col items-end">
    <div class="flex items-center justify-end gap-1.5">
      {#if prefix}
        <span class="text-xs text-muted-foreground">{prefix}</span>
      {/if}
      <Input
        type="number"
        {step}
        {min}
        value={value ?? ""}
        aria-label={label}
        class="w-20 text-right sm:w-24"
        onchange={(e: Event & { currentTarget: HTMLInputElement }) => set(inputNumber(e))}
      />
      <span class="text-xs text-muted-foreground" data-testid="field-unit">{unit}</span>
    </div>
    {#if note}
      <p class="mt-1 max-w-56 whitespace-normal text-left text-xs text-warning">{note}</p>
    {/if}
  </div>
{/snippet}

{#if editable}
  <!-- Edit mode: compact input rows, no Card wrapper -->
  <div class="space-y-4">
    <div class="flex flex-wrap items-center justify-between gap-3">
      <div class="flex items-center gap-3">
        {#if icon}
          {@const Icon = icon}
          <div class="flex h-10 w-10 shrink-0 items-center justify-center rounded-lg bg-primary/10">
            <Icon class="h-5 w-5 {iconClass}" />
          </div>
        {/if}
        <div>
          <h3 class="font-medium">{title}</h3>
          {#if description}
            <p class="text-sm text-muted-foreground">{description}</p>
          {/if}
        </div>
      </div>
      <Button variant="outline" size="sm" onclick={addEntry}>
        <Plus class="h-4 w-4 mr-1" />
        Add time block
      </Button>
    </div>

    <Table.Root>
      <Table.Header>
        <Table.Row>
          <Table.Head>Start time</Table.Head>
          <Table.Head class="text-right">
            {isRange ? `Low and high (${unit})` : unit}
          </Table.Head>
          <Table.Head class="w-10"></Table.Head>
        </Table.Row>
      </Table.Header>
      <Table.Body>
        {#each entries as entry, i (i)}
          <Table.Row>
            <Table.Cell>
              <Input
                type="time"
                value={entry.time ?? "00:00"}
                class="w-28"
                onchange={(e: Event & { currentTarget: HTMLInputElement }) =>
                  updateEntryTime(i, e.currentTarget.value)
                }
              />
            </Table.Cell>
            <Table.Cell class="align-top">
              {#if isRange}
                <!-- Wraps to one field per line on a narrow screen, each keeping its unit. -->
                <div class="flex flex-wrap justify-end gap-2">
                  {@render numberField(
                    entry.low,
                    `Low from ${entry.time}`,
                    (v) => updateEntryLow(i, v),
                    "Low"
                  )}
                  {@render numberField(
                    entry.high,
                    `High from ${entry.time}`,
                    (v) => updateEntryHigh(i, v),
                    "High"
                  )}
                </div>
              {:else}
                {@render numberField(entry.value, `${title} from ${entry.time}`, (v) =>
                  updateEntryValue(i, v)
                )}
              {/if}
            </Table.Cell>
            <Table.Cell>
              <Button
                variant="ghost-destructive"
                size="icon-sm"
                disabled={entries.length <= 1}
                aria-label="Remove the time block from {entry.time || '00:00'}, {title}"
                onclick={() => removeEntry(i)}
              >
                <Trash2 class="h-4 w-4" />
              </Button>
            </Table.Cell>
          </Table.Row>
        {:else}
          <Table.Row>
            <Table.Cell variant="muted" colspan={3} class="text-center py-4">
              No time blocks configured. Select "Add time block" to get started.
            </Table.Cell>
          </Table.Row>
        {/each}
      </Table.Body>
    </Table.Root>
  </div>
{:else}
  <!-- Read-only mode: Card with icon, title, description, and table -->
  <Card>
    <CardHeader class="pb-3">
      <div class="flex items-center justify-between gap-3">
        <div class="flex items-center gap-3">
          {#if icon}
            {@const Icon = icon}
            <div
              class="flex h-10 w-10 shrink-0 items-center justify-center rounded-lg bg-primary/10"
            >
              <Icon class="h-5 w-5 {iconClass}" />
            </div>
          {/if}
          <div>
            <CardTitle class="text-base">{title}</CardTitle>
            {#if description}
              <CardDescription size="sm">{description}</CardDescription>
            {/if}
          </div>
        </div>
        {@render actions?.()}
      </div>
    </CardHeader>
    <CardContent>
      <Table.Root>
        <Table.Header>
          <Table.Row>
            <Table.Head>Time</Table.Head>
            {#if isRange}
              <Table.Head class="text-right">Low ({unit})</Table.Head>
              <Table.Head class="text-right">High ({unit})</Table.Head>
            {:else}
              <Table.Head class="text-right">{unit}</Table.Head>
            {/if}
          </Table.Row>
        </Table.Header>
        <Table.Body>
          {#each entries as entry, i (i)}
            <Table.Row>
              <Table.Cell class="font-mono">
                {entry.time ?? "\u2013"}
              </Table.Cell>
              {#if isRange}
                <Table.Cell class="text-right font-mono">
                  {displayValue(entry.low)}
                </Table.Cell>
                <Table.Cell class="text-right font-mono">
                  {displayValue(entry.high)}
                </Table.Cell>
              {:else}
                <Table.Cell class="text-right font-mono">
                  {displayValue(entry.value)}
                </Table.Cell>
              {/if}
            </Table.Row>
          {:else}
            <Table.Row>
              <Table.Cell variant="muted" colspan={isRange ? 3 : 2} class="text-center py-4">
                No schedule entries configured.
              </Table.Cell>
            </Table.Row>
          {/each}
        </Table.Body>
      </Table.Root>
    </CardContent>
  </Card>
{/if}
