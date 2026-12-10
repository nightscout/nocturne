<script lang="ts">
  import AlertCircle from "@lucide/svelte/icons/circle-alert";
  import Clock from "@lucide/svelte/icons/clock";
  import { Button } from "#lib/components/ui/button/index.js";
  import type { AlarmProfileConfiguration } from "#lib/api/index.js";
  import type { AlarmEvent } from "#lib/websocket/types.js";
  import { heldModal } from "#lib/utils/held-modal.js";

  interface Props {
    event: AlarmEvent;
    profile: AlarmProfileConfiguration | null;
    isFlashing: boolean;
    showEmergencyButton?: boolean;
    onSnooze: (minutes?: number) => void;
    onDismiss: () => void;
    onEmergencyClick: () => void;
  }

  let {
    event,
    profile,
    isFlashing,
    showEmergencyButton = false,
    onSnooze,
    onDismiss,
    onEmergencyClick,
  }: Props = $props();

  let primaryAction = $state<HTMLElement | null>(null);

  $effect(() => {
    primaryAction?.focus();
  });
</script>

<!-- Screen flash overlay -->
{#if isFlashing && profile?.visual?.screenFlash}
  <div
    class="fixed inset-0 z-100 pointer-events-none bg-(--flash-color) opacity-30 transition-opacity duration-100"
    style:--flash-color={profile?.visual?.flashColor}
  ></div>
{/if}

<dialog
  {@attach heldModal}
  oncancel={(e) => e.preventDefault()}
  role="alertdialog"
  aria-labelledby="alarm-title"
  class="m-0 hidden open:flex h-dvh max-h-none w-screen max-w-none flex-col border-0 p-0 text-foreground bg-black/80 backdrop-blur-sm animate-in fade-in duration-300"
>
  <!-- Top Alarm Banner -->
  <div
    class="w-full bg-destructive text-destructive-foreground p-6 shadow-2xl animate-in slide-in-from-top duration-500"
  >
    <div class="container mx-auto max-w-lg text-center space-y-4">
      <div
        class="flex items-center justify-center gap-2 text-xl font-bold uppercase tracking-wider opacity-90 animate-pulse"
      >
        <AlertCircle class="h-6 w-6" />
        <span id="alarm-title">{event.title || "Alarm"}</span>
        <AlertCircle class="h-6 w-6" />
      </div>

      {#if event.message}
        <div class="text-6xl font-black tracking-tighter">
          {event.message}
        </div>
      {/if}

      {#if showEmergencyButton}
        <div class="mt-4 animate-in zoom-in duration-300">
          <Button
            variant="outline-destructive"
            size="xl"
            onclick={onEmergencyClick}
          >
            <AlertCircle />
            Emergency contacts
          </Button>
        </div>
      {/if}
    </div>
  </div>

  <!-- Actions Area (Bottom) -->
  <div
    class="flex-1 flex flex-col justify-end pb-12 container mx-auto max-w-lg px-4 gap-4"
  >
    {#if profile?.snooze?.options?.length}
      <div class="grid grid-cols-2 gap-3">
        {#each profile?.snooze?.options ?? [] as minutes, i (i)}
          <Button
            variant="secondary"
            size="xl"
            onclick={() => onSnooze(minutes)}
          >
            <Clock class="h-5 w-5 mr-2" />
            Snooze {minutes}m
          </Button>
        {/each}
      </div>
    {/if}

    <Button
      bind:ref={primaryAction}
      variant="destructive"
      size="xl"
      onclick={onDismiss}
    >
      Dismiss alarm
    </Button>
  </div>
</dialog>
