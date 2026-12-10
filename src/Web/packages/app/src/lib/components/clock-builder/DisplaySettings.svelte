<script lang="ts">
  import { bgLabel } from "#lib/utils/formatting.js";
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
  import type { ClockPartAccessDto, ClockSettings } from "#lib/api/index.js";
  import { page } from "$app/state";
  import { minutesText } from "#lib/utils/count-phrases.svelte.js";
  import { satisfiesScope } from "#lib/authorization/scopes.js";
  import {
    canAdd,
    clockSnoozeMinutes,
    missingScopeFor,
    missingScopeReason,
  } from "#lib/components/clock/clock-face-data.svelte.js";

  interface Props {
    settings: ClockSettings;
    hasBackgroundImage: boolean;
    open: boolean;
    onOpenChange: (open: boolean) => void;
    onSettingsChange: (settings: ClockSettings) => void;
    onReset: () => void;
    /** What the caller may put on a face, as the API reports it; undefined until it answers. */
    parts?: readonly ClockPartAccessDto[];
  }

  let {
    settings,
    hasBackgroundImage,
    open,
    onOpenChange,
    onSettingsChange,
    onReset,
    parts,
  }: Props = $props();

  type ClockAction = "allowAcknowledge" | "allowSnooze";

  // Acknowledge and snooze act for everyone, so they take the owner's own alerts.readwrite, which
  // only the API can judge (access through a team does not count).
  function actionMissing(action: ClockAction): string | null {
    return parts ? missingScopeFor(parts, "settings", action) : null;
  }

  function actionDisabled(action: ClockAction): boolean {
    return !settings.showAlerts || (!settings[action] && !canAdd(parts, "settings", action));
  }

  // A face that shows alerts hands them to anyone with its link, so only a
  // member who may read alerts can turn it on.
  const canShareAlerts = $derived(
    satisfiesScope(page.data.effectivePermissions ?? [], "alerts.read")
  );

  const snoozeMinutes = $derived(clockSnoozeMinutes(parts));
  const snoozeHelp = $derived(
    snoozeMinutes === null
      ? "A person at this clock can hold a button to snooze an alert. This stops the alert for all people, on all channels. Nocturne can make the snooze longer while glucose goes back to range. Urgent alerts cannot be snoozed. The alert history shows the name of this clock."
      : `A person at this clock can hold a button to snooze an alert for ${minutesText(snoozeMinutes)}. This stops the alert for all people, on all channels. Nocturne can make the snooze longer while glucose goes back to range. Urgent alerts cannot be snoozed. The alert history shows the name of this clock.`
  );

  function updateSetting<K extends keyof ClockSettings>(
    key: K,
    value: ClockSettings[K]
  ) {
    onSettingsChange({ ...settings, [key]: value });
  }
</script>

{#snippet action(key: ClockAction, label: string, help: string)}
  {@const missing = actionMissing(key)}
  <div class="flex items-start justify-between gap-2">
    <div class="space-y-1">
      <Label for="clock-{key}">{label}</Label>
      <p class="text-xs text-muted-foreground">{help}</p>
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
      onCheckedChange={(v: boolean) => updateSetting(key, !!v)}
      disabled={actionDisabled(key)}
    />
  </div>
{/snippet}

<Popover.Root {open} {onOpenChange}>
  <Popover.Trigger>
    <Button variant="outline" size="icon">
      <Settings class="size-4" />
    </Button>
  </Popover.Trigger>
  <Popover.Content class="w-72" side="bottom" align="end">
    <div class="space-y-4">
      <h4 class="font-medium">Display settings</h4>
      <div class="flex items-center justify-between gap-2">
        <Label>Glucose units</Label>
        <Select.Root
          type="single"
          value={settings.glucoseUnits ?? "mg/dl"}
          onValueChange={(v) => updateSetting("glucoseUnits", v)}
        >
          <Select.Trigger class="w-32">
            {bgLabel(settings.glucoseUnits === "mmol" ? "mmol" : "mg/dl")}
          </Select.Trigger>
          <Select.Content>
            <Select.Item value="mg/dl">mg/dL</Select.Item>
            <Select.Item value="mmol">mmol/L</Select.Item>
          </Select.Content>
        </Select.Root>
      </div>
      <div class="flex items-center justify-between gap-2">
        <Label>Time format</Label>
        <Select.Root
          type="single"
          value={settings.timeFormat ?? "12"}
          onValueChange={(v) => updateSetting("timeFormat", v)}
        >
          <Select.Trigger class="w-32">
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
        <Label>BG-colored background</Label>
        <Checkbox
          checked={settings.bgColor ?? false}
          onCheckedChange={(v: boolean) => updateSetting("bgColor", !!v)}
          disabled={hasBackgroundImage}
        />
      </div>
      <div class="space-y-2">
        <Label>Background image URL</Label>
        <Input
          type="url"
          placeholder="https://..."
          value={settings.backgroundImage ?? ""}
          oninput={(e: Event & { currentTarget: HTMLInputElement }) =>
            updateSetting(
              "backgroundImage",
              e.currentTarget.value || undefined
            )}
        />
        {#if hasBackgroundImage}
          <div class="space-y-2">
            <Label>
              Image brightness: {settings.backgroundOpacity}%
            </Label>
            <Slider
              type="single"
              value={settings.backgroundOpacity ?? 100}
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
        <Label>
          Stale threshold: {settings.staleMinutes ?? 13} min
        </Label>
        <Slider
          type="single"
          value={settings.staleMinutes ?? 13}
          onValueChange={(v: number) => updateSetting("staleMinutes", v)}
          min={0}
          max={60}
          step={1}
        />
      </div>
      <div class="flex items-center justify-between">
        <Label>Always show time</Label>
        <Checkbox
          checked={settings.alwaysShowTime ?? false}
          onCheckedChange={(v: boolean) => updateSetting("alwaysShowTime", !!v)}
        />
      </div>
      {#if canShareAlerts}
        <div class="flex items-start justify-between gap-2">
          <div class="space-y-1">
            <Label for="clock-showAlerts">Show firing alerts</Label>
            <p class="text-xs text-muted-foreground" data-testid="clock-showAlerts-limits">
              The clock shows the alerts that fire.
              {#if !settings.allowAcknowledge && !settings.allowSnooze}
                It cannot stop an alert.
              {/if}
              It makes a sound only after a person selects Sound on this screen on the device.
              Sound plays only while the clock page is open and the screen is on.
            </p>
          </div>
          <Checkbox
            id="clock-showAlerts"
            checked={settings.showAlerts ?? false}
            onCheckedChange={(v: boolean) =>
              onSettingsChange({
                ...settings,
                showAlerts: !!v,
                allowMarkSeen: v ? settings.allowMarkSeen : false,
                allowAcknowledge: v ? settings.allowAcknowledge : false,
                allowSnooze: v ? settings.allowSnooze : false,
              })}
          />
        </div>
        <div class="flex items-start justify-between gap-2">
          <div class="space-y-1">
            <Label for="clock-allowMarkSeen">Let viewers mark alerts as seen</Label>
            <p class="text-xs text-muted-foreground" data-testid="clock-allowMarkSeen-limits">
              A person at this clock can select Seen. This records that the clock saw the alert.
              It does not stop the alert.
            </p>
          </div>
          <Checkbox
            id="clock-allowMarkSeen"
            checked={settings.allowMarkSeen ?? false}
            onCheckedChange={(v: boolean) => updateSetting("allowMarkSeen", !!v)}
            disabled={!settings.showAlerts}
          />
        </div>
        {@render action(
          "allowAcknowledge",
          "Let viewers acknowledge alerts",
          "A person at this clock can hold a button to acknowledge an alert. This stops the alert for all people. The alert history shows the name of this clock."
        )}
        {@render action("allowSnooze", "Let viewers snooze alerts", snoozeHelp)}
      {/if}
      <div class="flex items-center justify-between">
        <Label>Screensaver mode (bouncing)</Label>
        <Checkbox
          checked={settings.screensaverMode ?? false}
          onCheckedChange={(v: boolean) => updateSetting("screensaverMode", !!v)}
        />
      </div>
      <Separator />
      <Button
        variant="outline"
        size="sm"
        onclick={onReset}
        class="w-full"
      >
        <RotateCcw class="size-3" />
        Reset to default
      </Button>
    </div>
  </Popover.Content>
</Popover.Root>
