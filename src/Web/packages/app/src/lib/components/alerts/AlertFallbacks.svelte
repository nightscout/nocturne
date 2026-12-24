<script lang="ts">
  import type { AlertFallbackResponse, ChannelType } from "@nocturne/api-client";
  import RadioTower from "@lucide/svelte/icons/radio-tower";
  import { cn } from "#lib/utils/index.js";
  import { channelLabel } from "./channelText.svelte";
  import { isChannelKind } from "./channelMeta";
  import { timelineTimeFormat } from "./receipts.svelte.js";
  import { relayFallbackReasonText } from "./relayText.svelte";

  interface Props {
    fallbacks: AlertFallbackResponse[] | undefined;
    /** When the alarm started and ended, which decide whether its times need a date. */
    startedAt: string | undefined;
    endedAt: string | null | undefined;
    class?: string;
  }

  let { fallbacks, startedAt, endedAt, class: className }: Props = $props();

  const formatTime = $derived(timelineTimeFormat(startedAt, endedAt));

  function name(type: ChannelType | undefined): string {
    return isChannelKind(type) ? channelLabel(type) : "A channel";
  }

  function statusText(status: string | undefined): string {
    switch (status) {
      case "delivered":
        return "Sent";
      case "failed":
        return "Not sent";
      default:
        return "Waiting";
    }
  }
</script>

{#if fallbacks?.length}
  <div class={cn("space-y-1 text-xs", className)} data-testid="alert-fallbacks">
    {#each fallbacks as fallback, i (i)}
      <p class="flex items-start gap-2">
        <RadioTower class="mt-0.5 size-3 shrink-0 text-muted-foreground" aria-hidden="true" />
        <span class="min-w-0 flex-1">
          {#if fallback.fromChannelType && fallback.fromViaRelay}
            {name(fallback.channelType)} got this alert because
            {name(fallback.fromChannelType)} uses Nocturne Relay, which did not send it.
          {:else if fallback.fromChannelType}
            {name(fallback.channelType)} got this alert because {name(fallback.fromChannelType)} did
            not send it.
          {:else}
            {name(fallback.channelType)} got this alert because a chat channel did not send it.
          {/if}
          {#if relayFallbackReasonText(fallback.reason)}
            <span class="text-muted-foreground">{relayFallbackReasonText(fallback.reason)}</span>
          {/if}
          <span class="text-muted-foreground">({statusText(fallback.status)})</span>
        </span>
        <time class="shrink-0 tabular-nums text-muted-foreground" datetime={fallback.at}>
          {formatTime(fallback.at)}
        </time>
      </p>
    {/each}
  </div>
{/if}
