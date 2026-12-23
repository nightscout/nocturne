<script lang="ts">
  import { bgLabel, typedPercent } from "#lib/utils/formatting.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Checkbox } from "#lib/components/ui/checkbox/index.js";
  import { Slider } from "#lib/components/ui/slider/index.js";
  import * as Select from "#lib/components/ui/select/index.js";
  import { Separator } from "#lib/components/ui/separator/index.js";
  import * as Popover from "#lib/components/ui/popover/index.js";
  import Settings from "@lucide/svelte/icons/settings";
  import RotateCcw from "@lucide/svelte/icons/rotate-ccw";
  import type { Snippet } from "svelte";
  import type { ClockPartAccessDto, ClockSettings } from "#lib/api/index.js";
  import { minutesText } from "#lib/utils/count-phrases.svelte.js";
  import {
    canAdd,
    clockSnoozeMinutes,
    missingScopeFor,
    missingScopeReason,
  } from "#lib/components/clock/clock-face-data.svelte.js";

  import { backgroundImageUrl } from "#lib/clock-builder/index.js";
  import { backgroundImageRefused } from "#lib/clock-builder/labels.svelte.js";

  interface Props {
    settings: ClockSettings;
    open: boolean;
    onOpenChange: (open: boolean) => void;
    onSettingsChange: (settings: ClockSettings) => void;
    onReset: () => void;
    /** What the caller may put on a face, as the API reports it; undefined until it answers. */
    parts?: readonly ClockPartAccessDto[];
    /** The settings of the face as last saved; undefined until it loads. */
    savedSettings?: ClockSettings;
  }

  let { settings, open, onOpenChange, onSettingsChange, onReset, parts, savedSettings }: Props =
    $props();

  const uid = $props.id();

  /** What the API gives a face that names no limit (`ClockSettings.StaleMinutes`). */
  const DEFAULT_STALE_MINUTES = 13;
  const staleMinutes = $derived(settings.staleMinutes ?? DEFAULT_STALE_MINUTES);
  const staleLabel = $derived(
    staleMinutes === 0
      ? "Old readings are not marked"
      : `Mark a reading as old after ${minutesText(staleMinutes)}`
  );

  const hasBackgroundImage = $derived(backgroundImageUrl(settings) !== undefined);
  const imageRefused = $derived(!!settings.backgroundImage && !hasBackgroundImage);
  const imageOpacity = $derived(settings.backgroundOpacity ?? 100);
  const opacityLabel = $derived(`Image opacity: ${typedPercent(imageOpacity)}`);

  type AlertSetting = "showAlerts" | "allowMarkSeen" | "allowAcknowledge" | "allowSnooze";

  // Each alert setting takes a scope the owner holds directly, which only the API can judge
  // (access through a team does not count).
  function settingMissing(key: AlertSetting): string | null {
    return parts ? missingScopeFor(parts, "settings", key) : null;
  }

  // A setting the face has on can always be turned off, even by a member who could not turn it on.
  // One the saved face has on can be turned back on before saving, as the API keeps it.
  function settingDisabled(key: AlertSetting): boolean {
    const needsAlertsShown = key !== "showAlerts" && !settings.showAlerts;
    const kept = settings[key] || savedSettings?.[key];
    return needsAlertsShown || (!kept && !canAdd(parts, "settings", key));
  }

  const snoozeMinutes = $derived(clockSnoozeMinutes(parts));
  const snoozeHelp = $derived(
    snoozeMinutes === null
      ? "A person at this clock can hold a button to snooze an alert. This stops the alert for all people, on all channels. Nocturne can make the snooze longer while glucose goes back to range. Urgent alerts cannot be snoozed. The alert history shows the name of this clock."
      : `A person at this clock can hold a button to snooze an alert for ${minutesText(snoozeMinutes)}. This stops the alert for all people, on all channels. Nocturne can make the snooze longer while glucose goes back to range. Urgent alerts cannot be snoozed. The alert history shows the name of this clock.`
  );

  function updateSetting<K extends keyof ClockSettings>(key: K, value: ClockSettings[K]) {
    onSettingsChange({ ...settings, [key]: value });
  }
</script>

{#snippet alertSetting(
  key: AlertSetting,
  label: string,
  help: Snippet,
  onChange: (on: boolean) => void
)}
  {@const missing = settingMissing(key)}
  <div class="flex items-start justify-between gap-2">
    <div class="space-y-1">
      <Label for="clock-{key}">{label}</Label>
      {@render help()}
      {#if missing !== null}
        {#if settings[key]}
          <p class="text-xs font-medium" data-testid="clock-{key}-not-offered">
            The clock does not offer this now.
          </p>
        {/if}
        <p class="text-xs text-muted-foreground" data-testid="clock-{key}-missing">
          {missingScopeReason(missing)}
        </p>
      {/if}
    </div>
    <Checkbox
      id="clock-{key}"
      checked={settings[key] ?? false}
      onCheckedChange={(v: boolean) => onChange(!!v)}
      disabled={settingDisabled(key)}
    />
  </div>
{/snippet}

{#snippet showAlertsHelp()}
  <p class="text-xs text-muted-foreground" data-testid="clock-showAlerts-limits">
    The clock shows each active alert.
    {#if !settings.allowAcknowledge && !settings.allowSnooze}
      It cannot stop an alert.
    {/if}
    It makes a sound only after a person selects Sound on this screen on the device. Sound plays
    only while the clock page is open and the screen is on.
  </p>
{/snippet}

{#snippet markSeenHelp()}
  <p class="text-xs text-muted-foreground" data-testid="clock-allowMarkSeen-limits">
    A person at this clock can select Seen. This records that the clock saw the alert. It does not
    stop the alert.
  </p>
{/snippet}

{#snippet acknowledgeHelp()}
  <p class="text-xs text-muted-foreground">
    A person at this clock can hold a button to acknowledge an alert. This stops the alert for all
    people. The alert history shows the name of this clock.
  </p>
{/snippet}

{#snippet snoozeHelpText()}
  <p class="text-xs text-muted-foreground">{snoozeHelp}</p>
{/snippet}

<Popover.Root {open} {onOpenChange}>
  <Popover.Trigger>
    {#snippet child({ props }: { props: Record<string, unknown> })}
      <Button {...props} variant="outline" size="icon" aria-label="Display settings">
        <Settings class="size-4" />
      </Button>
    {/snippet}
  </Popover.Trigger>
  <Popover.Content
    class="max-h-(--bits-popover-content-available-height) w-72 overflow-y-auto"
    side="bottom"
    align="end"
  >
    <div class="space-y-4">
      <h4 class="font-medium">Display settings</h4>
      <div class="flex items-center justify-between gap-2">
        <Label for="{uid}-units">Glucose units</Label>
        <Select.Root
          type="single"
          value={settings.glucoseUnits ?? "mg/dl"}
          onValueChange={(v) => updateSetting("glucoseUnits", v)}
        >
          <Select.Trigger id="{uid}-units" class="w-32">
            {bgLabel(settings.glucoseUnits === "mmol" ? "mmol" : "mg/dl")}
          </Select.Trigger>
          <Select.Content>
            <Select.Item value="mg/dl">mg/dL</Select.Item>
            <Select.Item value="mmol">mmol/L</Select.Item>
          </Select.Content>
        </Select.Root>
      </div>
      <div class="flex items-center justify-between gap-2">
        <Label for="{uid}-time-format">Time format</Label>
        <Select.Root
          type="single"
          value={settings.timeFormat ?? "12"}
          onValueChange={(v) => updateSetting("timeFormat", v)}
        >
          <Select.Trigger id="{uid}-time-format" class="w-32">
            {settings.timeFormat === "24" ? "24-hour" : "12-hour"}
          </Select.Trigger>
          <Select.Content>
            <Select.Item value="12">12-hour</Select.Item>
            <Select.Item value="24">24-hour</Select.Item>
          </Select.Content>
        </Select.Root>
      </div>
      <Separator />
      <div class="flex items-center justify-between">
        <Label for="{uid}-bg-color">Color the background by glucose</Label>
        <Checkbox
          id="{uid}-bg-color"
          checked={settings.bgColor ?? false}
          onCheckedChange={(v: boolean) => updateSetting("bgColor", !!v)}
          disabled={hasBackgroundImage}
        />
      </div>
      <div class="space-y-2">
        <Label for="{uid}-image">Background image address</Label>
        <Input
          id="{uid}-image"
          type="url"
          aria-invalid={imageRefused ? true : undefined}
          aria-describedby="{uid}-image-help{imageRefused ? ` ${uid}-image-error` : ''}"
          placeholder="https://..."
          value={settings.backgroundImage ?? ""}
          oninput={(e: Event & { currentTarget: HTMLInputElement }) =>
            updateSetting("backgroundImage", e.currentTarget.value || undefined)
          }
        />
        {#if imageRefused}
          <p id="{uid}-image-error" class="text-xs text-destructive">{backgroundImageRefused()}</p>
        {/if}
        <p id="{uid}-image-help" class="text-xs text-muted-foreground">
          Each screen loads the image from this address. The host of the image can see the IP
          address of each person who opens the clock.
        </p>
        {#if hasBackgroundImage}
          <div class="space-y-2">
            <p class="text-sm font-medium" aria-hidden="true">{opacityLabel}</p>
            <Slider
              type="single"
              thumbLabels={["Image opacity"]}
              value={imageOpacity}
              onValueChange={(v: number) => updateSetting("backgroundOpacity", v)}
              min={10}
              max={100}
              step={5}
            />
          </div>
        {/if}
      </div>
      <Separator />
      <div class="space-y-2">
        <p class="text-sm font-medium" aria-hidden="true">{staleLabel}</p>
        <Slider
          type="single"
          thumbLabels={["Minutes before a reading is marked as old"]}
          thumbValueText={(minutes) => (minutes === 0 ? "Off" : minutesText(minutes))}
          value={staleMinutes}
          onValueChange={(v: number) => updateSetting("staleMinutes", v)}
          min={0}
          max={60}
          step={1}
        />
        {#if staleMinutes === 0}
          <p class="text-xs text-muted-foreground">
            The check is off. An old reading stays on the clock as if it were new.
          </p>
        {/if}
      </div>
      <div class="flex items-center justify-between">
        <Label for="{uid}-time">Always show time</Label>
        <Checkbox
          id="{uid}-time"
          checked={settings.alwaysShowTime ?? false}
          onCheckedChange={(v: boolean) => updateSetting("alwaysShowTime", !!v)}
        />
      </div>
      {@render alertSetting("showAlerts", "Show active alerts", showAlertsHelp, (on) =>
        onSettingsChange({
          ...settings,
          showAlerts: on,
          allowMarkSeen: on ? settings.allowMarkSeen : false,
          allowAcknowledge: on ? settings.allowAcknowledge : false,
          allowSnooze: on ? settings.allowSnooze : false,
        })
      )}
      {@render alertSetting(
        "allowMarkSeen",
        "Let viewers mark alerts as seen",
        markSeenHelp,
        (on) => updateSetting("allowMarkSeen", on)
      )}
      {@render alertSetting(
        "allowAcknowledge",
        "Let viewers acknowledge alerts",
        acknowledgeHelp,
        (on) => updateSetting("allowAcknowledge", on)
      )}
      {@render alertSetting("allowSnooze", "Let viewers snooze alerts", snoozeHelpText, (on) =>
        updateSetting("allowSnooze", on)
      )}
      <div class="flex items-center justify-between">
        <Label for="{uid}-screensaver">Screensaver: the clock moves around the screen</Label>
        <Checkbox
          id="{uid}-screensaver"
          checked={settings.screensaverMode ?? false}
          onCheckedChange={(v: boolean) => updateSetting("screensaverMode", !!v)}
        />
      </div>
      <Separator />
      <Button variant="outline" size="sm" onclick={onReset} class="w-full">
        <RotateCcw class="size-3" />
        Reset to default
      </Button>
    </div>
  </Popover.Content>
</Popover.Root>
