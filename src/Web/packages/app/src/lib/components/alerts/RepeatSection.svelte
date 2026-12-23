<script lang="ts">
  import type { AlertRenotify, AlertRuleSettingOptionsResponse } from "@nocturne/api-client";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import { Switch } from "#lib/components/ui/switch/index.js";
  import * as Select from "#lib/components/ui/select/index.js";
  import Plus from "@lucide/svelte/icons/plus";
  import X from "@lucide/svelte/icons/x";
  import { plural } from "#lib/utils/plural.js";
  import { channelLabel } from "./channelText.svelte";
  import { isNotSending } from "./channelState.svelte";
  import { findChannelMeta } from "./channelMeta";
  import { currentChannelState, highestLevel, wholeWithin, type ChannelDef } from "./types";

  interface Props {
    /** How often the open alert is sent again, and its escalation steps; null sends it once. */
    renotify: AlertRenotify | null;
    /** This rule's channels, as edited; each carries the level it starts at. */
    channels: ChannelDef[];
    /** The limits the engine holds a repeat to; undefined until they load. */
    options?: AlertRuleSettingOptionsResponse;
    /** Why a save was refused over the interval, until the interval changes. */
    intervalRefusal?: string;
    /** Whether the reader can change the rule. */
    canEdit: boolean;
  }

  let {
    renotify = $bindable(),
    channels = $bindable(),
    options,
    intervalRefusal,
    canEdit,
  }: Props = $props();

  const DEFAULT_INTERVAL_MINUTES = 15;

  const minInterval = $derived(options?.minRenotifyIntervalMinutes);
  const maxInterval = $derived(options?.maxRenotifyIntervalMinutes);
  const minAfter = $derived(options?.minRenotifyStepAfter);
  const minLevel = $derived(options?.minRenotifyLevel);
  const maxSteps = $derived(options?.maxRenotifySteps);
  const maxLevel = $derived(options?.maxRenotifyLevel);
  const intervalBounded = $derived(minInterval !== undefined && maxInterval !== undefined);
  const steps = $derived(renotify?.steps ?? []);
  const highest = $derived(highestLevel(renotify));
  const levels = $derived(Array.from({ length: highest + 1 }, (_, l) => l));
  const levelOptions = $derived(
    options?.minRenotifyLevel !== undefined && maxLevel !== undefined
      ? Array.from(
          { length: maxLevel - options.minRenotifyLevel + 1 },
          (_, i) => options.minRenotifyLevel! + i
        )
      : [...new Set(steps.flatMap((s) => (s.level === undefined ? [] : [s.level])))]
  );
  const lastLevel = $derived(steps.at(-1)?.level ?? 0);
  const addBlocked = $derived(
    maxSteps !== undefined && steps.length >= maxSteps
      ? `An alert can have ${plural(maxSteps, ["# step", "# steps"])} at most.`
      : maxLevel !== undefined && lastLevel >= maxLevel
        ? `The last step uses level ${maxLevel}, the highest level.`
        : undefined
  );
  const intervalError = $derived(
    renotify && !wholeWithin(renotify.intervalMinutes, minInterval, maxInterval)
      ? intervalBounded
        ? `Use a whole number from ${minInterval} to ${maxInterval}.`
        : "Use a whole number."
      : intervalRefusal
  );
  const effectiveLevels = $derived(
    channels.map((c) => ((c.fromLevel ?? 0) <= highest ? (c.fromLevel ?? 0) : 0))
  );
  const firstAlertChannels = $derived(effectiveLevels.filter((l) => l === 0).length);
  const notSending = $derived(channels.map((c) => isNotSending(currentChannelState(c))));
  const firstAlertFallsBack = $derived(
    firstAlertChannels > 0 &&
      effectiveLevels.every((level, i) => level > 0 || notSending[i]) &&
      effectiveLevels.some((level, i) => level > 0 && !notSending[i])
  );

  function afterFloor(i: number): number | undefined {
    return i === 0 ? minAfter : (steps[i - 1].after ?? 0) + 1;
  }

  function afterError(i: number): string | undefined {
    const floor = afterFloor(i);
    if (wholeWithin(steps[i].after, floor, undefined)) return undefined;
    if (i > 0) return `Use a whole number more than ${(floor ?? 1) - 1}.`;
    return floor === undefined ? "Use a whole number." : `Use a whole number, ${floor} or more.`;
  }

  function levelFloor(i: number): number | undefined {
    return i === 0 ? minLevel : (steps[i - 1].level ?? 0) + 1;
  }

  function levelError(i: number): string | undefined {
    const floor = levelFloor(i);
    return floor === undefined || (steps[i].level ?? 0) >= floor
      ? undefined
      : `Use a level higher than level ${floor - 1}.`;
  }

  function setOn(on: boolean): void {
    renotify = on ? { intervalMinutes: DEFAULT_INTERVAL_MINUTES, steps: [] } : null;
  }

  function wholeNumber(raw: string): number | undefined {
    return raw === "" ? undefined : Number(raw);
  }

  function setInterval(raw: string): void {
    if (renotify) renotify = { ...renotify, intervalMinutes: wholeNumber(raw) };
  }

  function setStep(i: number, field: "after" | "level", value: number | undefined): void {
    if (!renotify) return;
    renotify = {
      ...renotify,
      steps: steps.map((s, j) => (j === i ? { ...s, [field]: value } : s)),
    };
  }

  function addStep(): void {
    if (!renotify || addBlocked) return;
    const last = steps.at(-1);
    renotify = {
      ...renotify,
      steps: [
        ...steps,
        {
          after: last ? (last.after ?? 0) + 1 : (minAfter ?? 1),
          level: last ? (last.level ?? 0) + 1 : (minLevel ?? 1),
        },
      ],
    };
  }

  function removeStep(i: number): void {
    if (renotify) renotify = { ...renotify, steps: steps.filter((_, j) => j !== i) };
  }

  function levelLabel(level: number): string {
    return level === 0 ? "Level 0 (every alert)" : `Level ${level}`;
  }

  function channelName(c: ChannelDef): string {
    const meta = findChannelMeta(c.channelType);
    const kind = meta ? channelLabel(meta.type) : c.channelType;
    return c.destinationLabel ? `${kind}: ${c.destinationLabel}` : kind;
  }

  /**
   * Whether the channel is the only one that gets the first alert, so it cannot wait for a later
   * one.
   */
  function holdsTheFirstAlert(i: number): boolean {
    return effectiveLevels[i] === 0 && firstAlertChannels === 1;
  }

  /** Whether the channel is at level 0 but the API says it does not send, so it gets no first alert. */
  function missesTheFirstAlert(i: number): boolean {
    return effectiveLevels[i] === 0 && notSending[i];
  }

  function levelDescription(i: number): string | undefined {
    const ids = [
      holdsTheFirstAlert(i) ? "alert-channel-level-first" : undefined,
      missesTheFirstAlert(i) ? `alert-channel-level-${i}-not-sending` : undefined,
    ].filter((id) => id !== undefined);
    return ids.length > 0 ? ids.join(" ") : undefined;
  }
</script>

<div class="space-y-4" data-testid="alert-repeat">
  <div class="flex items-center gap-2">
    <Switch id="alert-repeat-on" checked={renotify !== null} onCheckedChange={setOn} />
    <Label for="alert-repeat-on" variant="option">
      Send the alert again until someone acknowledges it
    </Label>
  </div>

  {#if renotify}
    <div class="space-y-1.5">
      <Label for="alert-repeat-interval">Minutes between alerts</Label>
      <Input
        id="alert-repeat-interval"
        type="number"
        class="max-w-32"
        min={minInterval}
        max={maxInterval}
        step="1"
        aria-invalid={intervalError !== undefined}
        aria-describedby={
          intervalError ? "alert-repeat-interval-error" : "alert-repeat-interval-help"
        }
        value={renotify.intervalMinutes ?? ""}
        oninput={(e: Event & { currentTarget: HTMLInputElement }) =>
          setInterval(e.currentTarget.value)
        }
      />
      {#if intervalError}
        <p id="alert-repeat-interval-error" class="text-xs text-destructive">{intervalError}</p>
      {:else}
        <p id="alert-repeat-interval-help" class="text-xs text-muted-foreground">
          {intervalBounded
            ? `A whole number from ${minInterval} to ${maxInterval}.`
            : "A whole number of minutes."}
          A snooze stops the alert from repeating until the snooze ends.
        </p>
      {/if}
    </div>

    <div class="space-y-2">
      <p class="text-sm font-medium">Levels</p>
      <p class="text-xs text-muted-foreground">
        A level tells a channel or a phone how strongly to show the alert. Each step sets a higher
        level after the alert repeats a number of times.
      </p>
      <ul class="space-y-2">
        {#each steps as step, i (i)}
          {@const after = afterError(i)}
          {@const level = levelError(i)}
          <li class="space-y-1" data-testid="alert-repeat-step">
            <div class="flex flex-wrap items-center gap-2">
              <Label size="sm" for="alert-repeat-after-{i}">After the alert repeats</Label>
              <Input
                id="alert-repeat-after-{i}"
                type="number"
                class="max-w-20"
                min={afterFloor(i)}
                step="1"
                aria-invalid={after !== undefined}
                aria-describedby={after ? `alert-repeat-after-${i}-error` : undefined}
                value={step.after ?? ""}
                oninput={(e: Event & { currentTarget: HTMLInputElement }) =>
                  setStep(i, "after", wholeNumber(e.currentTarget.value))
                }
              />
              <Label size="sm" for="alert-repeat-level-{i}">times, use</Label>
              <Select.Root
                type="single"
                value={String(step.level ?? levelFloor(i) ?? 0)}
                onValueChange={(v) => setStep(i, "level", Number(v))}
              >
                <Select.Trigger
                  id="alert-repeat-level-{i}"
                  size="sm"
                  class="w-28"
                  aria-invalid={level !== undefined}
                  aria-describedby={level ? `alert-repeat-level-${i}-error` : undefined}
                >
                  {levelLabel(step.level ?? levelFloor(i) ?? 0)}
                </Select.Trigger>
                <Select.Content>
                  {#each levelOptions as option (option)}
                    <Select.Item
                      value={String(option)}
                      label={levelLabel(option)}
                      disabled={option < (levelFloor(i) ?? 0)}
                    />
                  {/each}
                </Select.Content>
              </Select.Root>
              <Button
                type="button"
                variant="ghost"
                size="icon"
                aria-label="Remove step {i + 1}"
                onclick={() => removeStep(i)}
              >
                <X class="h-4 w-4" />
              </Button>
            </div>
            {#if after}
              <p id="alert-repeat-after-{i}-error" class="text-xs text-destructive">{after}</p>
            {/if}
            {#if level}
              <p id="alert-repeat-level-{i}-error" class="text-xs text-destructive">{level}</p>
            {/if}
          </li>
        {/each}
      </ul>
      {#if steps.length > 1}
        <p class="text-xs text-muted-foreground">
          Each step starts after more repeats, and uses a higher level, than the step before it.
        </p>
      {/if}
      <Button
        type="button"
        variant="outline"
        size="sm"
        onclick={addStep}
        disabled={addBlocked !== undefined}
        aria-describedby={addBlocked ? "alert-repeat-steps-full" : undefined}
      >
        <Plus class="h-4 w-4" />
        Add a step
      </Button>
      {#if addBlocked}
        <p id="alert-repeat-steps-full" class="text-xs text-muted-foreground">{addBlocked}</p>
      {/if}
    </div>

    {#if steps.length > 0}
      <div class="space-y-2" data-testid="alert-repeat-channel-levels">
        <p class="text-sm font-medium">Channel levels</p>
        <p class="text-xs text-muted-foreground">
          A channel gets the alert at its level or a higher level. The first alert is level 0.
        </p>
        <ul class="space-y-2">
          {#each channels as channel, i (channel._uid ?? i)}
            {@const holds = holdsTheFirstAlert(i)}
            <li class="flex flex-wrap items-center gap-2">
              <Label size="sm" for="alert-channel-level-{i}" class="min-w-40">
                {channelName(channel)}
              </Label>
              <Select.Root
                type="single"
                value={String(effectiveLevels[i])}
                onValueChange={(v) => {
                  channels[i].fromLevel = Number(v);
                }}
              >
                <Select.Trigger
                  id="alert-channel-level-{i}"
                  size="sm"
                  class="w-44"
                  aria-describedby={levelDescription(i)}
                >
                  {levelLabel(effectiveLevels[i])}
                </Select.Trigger>
                <Select.Content>
                  {#each levels as level (level)}
                    <Select.Item
                      value={String(level)}
                      label={levelLabel(level)}
                      disabled={holds && level > 0}
                    />
                  {/each}
                </Select.Content>
              </Select.Root>
              {#if missesTheFirstAlert(i)}
                <p id="alert-channel-level-{i}-not-sending" class="text-xs text-muted-foreground">
                  This channel does not send, so it does not get the first alert.
                </p>
              {/if}
            </li>
          {/each}
        </ul>
        {#if channels.length > 0 && firstAlertChannels === 0}
          <p class="text-xs text-destructive" data-testid="alert-repeat-no-first-alert">
            The first alert goes to no channel.
            {#if canEdit}
              Set one channel to level 0.
            {/if}
          </p>
        {:else if firstAlertFallsBack}
          <p class="text-xs text-status-warning" data-testid="alert-repeat-first-alert-falls-back">
            No level 0 channel sends, so the first alert goes to the next level that has a channel
            that sends.
          </p>
        {/if}
        {#if firstAlertChannels === 1}
          <p id="alert-channel-level-first" class="text-xs text-muted-foreground">
            One channel must get the first alert, so the only channel at level 0 stays at level 0.
          </p>
        {/if}
      </div>
    {/if}
  {/if}
</div>
