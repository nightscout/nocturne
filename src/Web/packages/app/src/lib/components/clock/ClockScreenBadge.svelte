<script lang="ts">
  import { ClockScreenState, type ClockScreenStatus } from "#lib/api/index.js";
  import { Now } from "#lib/hooks/now.svelte.js";
  import { relativeAge } from "#lib/utils/formatting.js";
  import { plural } from "#lib/utils/plural.js";
  import Monitor from "@lucide/svelte/icons/monitor";
  import MonitorCheck from "@lucide/svelte/icons/monitor-check";
  import MonitorOff from "@lucide/svelte/icons/monitor-off";
  import Moon from "@lucide/svelte/icons/moon";

  interface Props {
    /** What the screens showing the face last reported; nothing shows while it is not known. */
    screen?: ClockScreenStatus;
    class?: string;
  }

  let { screen, class: className }: Props = $props();
  const now = new Now();
  const state = $derived(screen?.state);
  const screensOn = $derived(screen?.screensOn ?? 0);
</script>

{#if state}
  <span
    class={["inline-flex items-center gap-1.5 text-sm text-muted-foreground", className]}
    data-screen-state={state}
  >
    {#if state === ClockScreenState.On}
      <MonitorCheck class="size-4 text-primary" aria-hidden="true" />
      {#if screensOn > 1}
        {plural(screensOn, ["On now on # screen", "On now on # screens"])}
      {:else}
        On now
      {/if}
    {:else if state === ClockScreenState.Asleep}
      <Moon class="size-4" aria-hidden="true" />
      Screen asleep
    {:else if state === ClockScreenState.Away}
      <MonitorOff class="size-4" aria-hidden="true" />
      Last seen {relativeAge(screen?.lastSeenAt, { now: now.current })}
    {:else if state === ClockScreenState.Never}
      <Monitor class="size-4" aria-hidden="true" />
      Not opened yet
    {/if}
  </span>
{/if}
