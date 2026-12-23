<!--
  What a member needs to put a clock face on another device: its link as a QR code and as text, and
  what that device shows, who can see it, what it can do when an alert fires, and how to stop it.
  What it says about alerts follows the face's saved settings and what its owner may give now.
-->
<script lang="ts">
  import QRCode from "qrcode";
  import { page } from "$app/state";
  import * as Dialog from "#lib/components/ui/dialog/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import CopyButton from "#lib/components/members/CopyButton.svelte";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import { minutesText } from "#lib/utils/count-phrases.svelte.js";
  import type { ClockPartAccessDto, ClockSettings } from "#lib/api/index.js";
  import {
    clockSnoozeMinutes,
    missingScopeFor,
    missingScopeReason,
  } from "./clock-face-data.svelte.js";

  interface Props {
    open: boolean;
    onOpenChange: (open: boolean) => void;
    faceId: string;
    faceName?: string;
    /** The face's saved settings; undefined while they load. */
    settings?: ClockSettings;
    /** The settings could not be read. */
    settingsFailed?: boolean;
    /** What the owner may give a face, as the API reports it; undefined until it answers. */
    parts?: readonly ClockPartAccessDto[];
    /** What the owner may give could not be read. */
    partsFailed?: boolean;
  }

  let {
    open,
    onOpenChange,
    faceId,
    faceName,
    settings,
    settingsFailed = false,
    parts,
    partsFailed = false,
  }: Props = $props();

  const link = $derived(`${page.url.origin}/clock/${faceId}`);

  const qrCode = $derived(
    open
      ? QRCode.toDataURL(link, {
          width: 240,
          margin: 2,
          color: { dark: "#000000", light: "#ffffff" },
        })
      : null
  );

  type ClockAction = "allowAcknowledge" | "allowSnooze";

  /** Why the face does not offer an action it has turned on; null when it offers it. */
  function notOffered(loaded: readonly ClockPartAccessDto[], action: ClockAction): string | null {
    const missing = missingScopeFor(loaded, "settings", action);
    return missing === null ? null : missingScopeReason(missing);
  }

  const showsAlerts = $derived(settings?.showAlerts ?? false);
</script>

{#snippet alertActions(face: ClockSettings, loaded: readonly ClockPartAccessDto[])}
  {@const acknowledgeOff = notOffered(loaded, "allowAcknowledge")}
  {@const snoozeOff = notOffered(loaded, "allowSnooze")}
  {@const canAcknowledge = !!face.allowAcknowledge && acknowledgeOff === null}
  {@const canSnooze = !!face.allowSnooze && snoozeOff === null}
  {@const snoozeMinutes = clockSnoozeMinutes(loaded)}
  <ul class="list-disc space-y-1 pl-5 text-muted-foreground">
    <li>The screen shows the alert.</li>
    {#if !canAcknowledge && !canSnooze}
      <li>A person at the screen cannot stop the alert.</li>
    {/if}
    {#if face.allowMarkSeen}
      <li>
        A person can select Seen. This records that the clock saw the alert. It does not stop the
        alert.
      </li>
    {/if}
    {#if canAcknowledge}
      <li>
        A person can hold a button to acknowledge the alert. This stops the alert for all people,
        also on their phones.
      </li>
    {:else if face.allowAcknowledge && acknowledgeOff}
      <li>The clock does not offer acknowledge now. {acknowledgeOff}</li>
    {/if}
    {#if canSnooze}
      <li>
        {#if snoozeMinutes === null}
          A person can hold a button to snooze the alert.
        {:else}
          A person can hold a button to snooze the alert for {minutesText(snoozeMinutes)} for each
          press.
        {/if}
        Nocturne can make the snooze longer while glucose goes back to range. Urgent alerts cannot
        be snoozed.
      </li>
    {:else if face.allowSnooze && snoozeOff}
      <li>The clock does not offer snooze now. {snoozeOff}</li>
    {/if}
    <li>
      The screen makes a sound only after a person selects Sound on this screen on the device. Sound
      plays only while the clock page is open and the screen is on.
    </li>
  </ul>
{/snippet}

<Dialog.Root {open} {onOpenChange}>
  <Dialog.Content
    class="max-h-[90dvh] overflow-y-auto sm:max-w-lg"
    data-testid="clock-screen-setup"
  >
    <Dialog.Header>
      <Dialog.Title>Set up a screen</Dialog.Title>
      <Dialog.Description>Open this on the device. It does not need to sign in.</Dialog.Description>
    </Dialog.Header>

    <div class="flex justify-center">
      {#if qrCode}
        {#await qrCode}
          <Loader2 class="size-8 animate-spin text-muted-foreground" />
        {:then url}
          <img src={url} alt="QR code of the clock link" width="240" height="240" class="rounded" />
        {:catch}
          <p class="text-sm text-muted-foreground">Could not make the QR code. Use the link.</p>
        {/await}
      {/if}
    </div>

    <div class="flex gap-2">
      <Input readonly value={link} aria-label="Clock link" class="min-w-0 flex-1 font-mono" />
      <CopyButton text={link} label="Copy link" class="shrink-0" />
    </div>

    {#if settings}
      <div class="space-y-4 text-sm">
        <section class="space-y-1">
          <h3 class="font-medium">What the screen shows</h3>
          <p class="text-muted-foreground">
            {#if faceName}
              The screen shows the clock face "{faceName}" with live data.
            {:else}
              The screen shows this clock face with live data.
            {/if}
            {#if showsAlerts}
              It also shows the alerts that fire.
            {:else}
              It does not show alerts.
            {/if}
          </p>
          <p class="text-muted-foreground">
            If the browser lets it, the clock keeps the screen on while the clock is open.
          </p>
        </section>

        <section class="space-y-1">
          <h3 class="font-medium">Who can see it</h3>
          <p class="text-muted-foreground">
            Anyone with this link can see the clock. They do not need an account.
          </p>
        </section>

        {#if showsAlerts}
          <section class="space-y-1" data-testid="clock-screen-setup-alerts">
            <h3 class="font-medium">When an alert fires</h3>
            {#if parts}
              {@render alertActions(settings, parts)}
            {:else if partsFailed}
              <p class="text-muted-foreground" data-testid="clock-screen-setup-parts-failed">
                Could not read what the clock can do when an alert fires. Close this window and try
                again.
              </p>
            {:else}
              <Loader2 class="size-5 animate-spin text-muted-foreground" />
            {/if}
          </section>
        {/if}

        <section class="space-y-1">
          <h3 class="font-medium">How to stop it</h3>
          <p class="text-muted-foreground">
            To stop all screens, delete this clock face. The link then stops working. In about one
            minute, each open screen shows that the clock cannot be found.
          </p>
          {#if showsAlerts}
            <p class="text-muted-foreground">
              To stop the alerts on the screen, clear "Show firing alerts" in the display settings
              of the clock face.
            </p>
          {/if}
        </section>
      </div>
    {:else if settingsFailed}
      <p class="text-sm text-muted-foreground" data-testid="clock-screen-setup-settings-failed">
        Could not read the settings of this clock face. Close this window and try again.
      </p>
    {:else}
      <div class="flex justify-center py-2">
        <Loader2 class="size-5 animate-spin text-muted-foreground" />
      </div>
    {/if}
  </Dialog.Content>
</Dialog.Root>
