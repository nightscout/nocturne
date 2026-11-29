<script lang="ts">
  import { ClockScreenState, type ClockScreenStatus } from "#lib/api/index.js";
  import { Now } from "#lib/hooks/now.svelte.js";
  import { relativeAge } from "#lib/utils/formatting.js";
  import Monitor from "@lucide/svelte/icons/monitor";
  import MonitorCheck from "@lucide/svelte/icons/monitor-check";
  import MonitorOff from "@lucide/svelte/icons/monitor-off";
  import Moon from "@lucide/svelte/icons/moon";

  interface Props {
    /** What the screens showing the face last reported; a face with none reads as not opened. */
    screen?: ClockScreenStatus;
    class?: string;
  }

  let { screen, class: className }: Props = $props();
  const now = new Now();
  const state = $derived(screen?.state ?? ClockScreenState.Never);
</script>

<span
  class={["inline-flex items-center gap-1.5 text-sm text-muted-foreground", className]}
  data-screen-state={state}
>
  {#if state === ClockScreenState.On}
    <MonitorCheck class="size-4 text-primary" aria-hidden="true" />
    On now
  {:else if state === ClockScreenState.Asleep}
    <Moon class="size-4" aria-hidden="true" />
    Screen asleep
  {:else if state === ClockScreenState.Away}
    <MonitorOff class="size-4" aria-hidden="true" />
    Last seen {relativeAge(screen?.lastSeenAt, { now: now.current })}
  {:else}
    <Monitor class="size-4" aria-hidden="true" />
    Not opened yet
  {/if}
</span>
