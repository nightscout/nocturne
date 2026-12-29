<script lang="ts">
  import { Button } from "#lib/components/ui/button/index.js";
  import * as Select from "#lib/components/ui/select/index.js";
  import Play from "@lucide/svelte/icons/play";
  import Pause from "@lucide/svelte/icons/pause";
  import RotateCcw from "@lucide/svelte/icons/rotate-ccw";
  import type { AlertReplayEventKind, AlertRuleSeverity } from "@nocturne/api-client";
  import { isEnd, isSilent, type AlertSpan } from "./replaySpans";
  import { severityVar } from "./severity";
  import { formatDateTimeCompact } from "#lib/utils/formatting.js";

  interface EventTick {
    tMs: number;
    severity: AlertRuleSeverity | string | undefined;
    ruleId?: string;
    kind?: AlertReplayEventKind;
  }

  interface Props {
    playing: boolean;
    playPct: number;
    maxPct: number;
    currentDate: Date | null;
    speed: number;
    events: EventTick[];
    /** The time each alert was active in the whole window. */
    spans: AlertSpan[];
    windowStartMs: number;
    windowEndMs: number;
    onPlayPause: () => void;
    onReset: () => void;
    onSeek: (pct: number) => void;
    /** The rule under edit. Its ticks run the full height of the strip. */
    highlightRuleId?: string;
  }

  let {
    playing,
    playPct,
    maxPct,
    currentDate,
    speed = $bindable(),
    events,
    spans,
    windowStartMs,
    windowEndMs,
    onPlayPause,
    onReset,
    onSeek,
    highlightRuleId,
  }: Props = $props();

  const SPEED_OPTIONS: number[] = [0.25, 0.5, 1, 2];

  const span = $derived(Math.max(1, windowEndMs - windowStartMs));

  function xPctOf(ms: number): number {
    return Math.max(0, Math.min(100, ((ms - windowStartMs) / span) * 100));
  }

  // Pre-compute each tick's xPct so the SVG layer just maps over them.
  const tickList = $derived(
    events
      .filter((e) => Number.isFinite(e.tMs))
      .map((e) => ({
        ...e,
        xPct: xPctOf(e.tMs),
      }))
  );

  function handleStripPointerDown(e: PointerEvent & { currentTarget: SVGSVGElement }): void {
    const target = e.currentTarget;
    const rect = target.getBoundingClientRect();
    const pct = Math.max(0, Math.min(100, ((e.clientX - rect.left) / rect.width) * 100));
    onSeek(pct);
  }

  function handleSpeedChange(value: string): void {
    const next = Number(value);
    if (Number.isFinite(next)) speed = next;
  }
</script>

<!-- Narrow, the strip takes a row of its own under the controls. -->
<div class="flex flex-wrap items-center gap-2">
  <Button
    variant="outline"
    size="icon-sm"
    class="shrink-0"
    onclick={onPlayPause}
    aria-label={playing ? "Pause" : "Play"}
  >
    {#if playing}
      <Pause class="h-4 w-4" />
    {:else}
      <Play class="h-4 w-4" />
    {/if}
  </Button>
  <Button variant="outline" size="icon-sm" class="shrink-0" onclick={onReset} aria-label="Reset">
    <RotateCcw class="h-4 w-4" />
  </Button>

  <Select.Root type="single" value={String(speed)} onValueChange={handleSpeedChange}>
    <Select.Trigger size="sm" class="w-20" aria-label="Playback speed">{speed}x</Select.Trigger>
    <Select.Content>
      {#each SPEED_OPTIONS as opt (opt)}
        <Select.Item value={String(opt)} label={`${opt}x`} />
      {/each}
    </Select.Content>
  </Select.Root>

  <!-- Event tick strip. SVG so we can layer playhead + ticks at exact pixel
       positions and react to the same pointer event for click-to-scrub. -->
  <svg
    role="presentation"
    data-testid="playback-tick-strip"
    class="order-last h-8 basis-full cursor-pointer rounded border bg-muted/20 @md:order-none @md:basis-0 @md:flex-1"
    viewBox="0 0 100 32"
    preserveAspectRatio="none"
    onpointerdown={handleStripPointerDown}
  >
    <!-- Max-seen progress fill (so the strip mirrors how far the run got). -->
    <rect x="0" y="0" width={maxPct} height="32" class="fill-muted/40" />
    <!-- Playhead vertical line. -->
    <line
      x1={playPct}
      x2={playPct}
      y1="0"
      y2="32"
      vector-effect="non-scaling-stroke"
      class="stroke-foreground/80"
      stroke-width="1.5"
    />
    {#each spans as active, i (`${active.ruleId ?? "x"}:${active.startMs}:${i}`)}
      {@const x = xPctOf(active.startMs)}
      <rect
        data-testid="event-span"
        data-rule-id={active.ruleId ?? ""}
        data-open={active.open}
        {x}
        y="26"
        width={xPctOf(active.endMs) - x}
        height="6"
        fill={severityVar(active.severity)}
        opacity={x > playPct ? 0.15 : active.silent ? 0.25 : 0.4}
      />
    {/each}
    {#each tickList as tick, i (`${tick.ruleId ?? "x"}:${tick.tMs}:${i}`)}
      {@const dimmed = tick.xPct > playPct}
      {@const isResolved = isEnd(tick.kind)}
      {@const isSuppressed = isSilent(tick.kind)}
      {@const isHighlighted = highlightRuleId !== undefined && tick.ruleId === highlightRuleId}
      <line
        data-testid="event-tick"
        data-highlighted={isHighlighted}
        data-rule-id={tick.ruleId ?? ""}
        data-kind={tick.kind ?? "fired"}
        x1={tick.xPct}
        x2={tick.xPct}
        y1={isHighlighted ? "0" : isResolved ? "8" : "20"}
        y2="32"
        vector-effect="non-scaling-stroke"
        stroke={severityVar(tick.severity)}
        stroke-width={isHighlighted ? "3" : isSuppressed ? "1.5" : "2"}
        stroke-dasharray={isSuppressed ? "2 2" : null}
        opacity={dimmed ? 0.35 : isSuppressed ? 0.6 : 1}
      />
    {/each}
  </svg>

  <span
    class="ml-auto font-mono text-xs text-muted-foreground tabular-nums shrink-0 w-32 text-right"
  >
    {currentDate ? formatDateTimeCompact(currentDate) : ""}
  </span>
</div>
