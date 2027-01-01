<script lang="ts">
  import { AlertTimelineEntryKind, type AlertTimelineEntryResponse } from "@nocturne/api-client";
  import * as Collapsible from "#lib/components/ui/collapsible/index.js";
  import ChevronRight from "@lucide/svelte/icons/chevron-right";
  import BellOff from "@lucide/svelte/icons/bell-off";
  import BellRing from "@lucide/svelte/icons/bell-ring";
  import Check from "@lucide/svelte/icons/check";
  import VolumeX from "@lucide/svelte/icons/volume-x";
  import Eye from "@lucide/svelte/icons/eye";
  import Tv from "@lucide/svelte/icons/tv";
  import Unplug from "@lucide/svelte/icons/unplug";
  import { cn } from "#lib/utils/index.js";
  import { timelineEntryText, timelineTimeFormat } from "./receipts.svelte.js";

  interface Props {
    timeline: AlertTimelineEntryResponse[] | undefined;
    /** When the alarm started and ended, which decide whether its times need a date. */
    startedAt: string | undefined;
    endedAt: string | null | undefined;
    class?: string;
  }

  let { timeline, startedAt, endedAt, class: className }: Props = $props();

  const formatTime = $derived(timelineTimeFormat(startedAt, endedAt));

  const icons = {
    [AlertTimelineEntryKind.Snoozed]: BellOff,
    [AlertTimelineEntryKind.SnoozeExtended]: BellOff,
    [AlertTimelineEntryKind.SnoozeEnded]: BellRing,
    [AlertTimelineEntryKind.Acknowledged]: Check,
    [AlertTimelineEntryKind.Muted]: VolumeX,
    [AlertTimelineEntryKind.AcknowledgementEnded]: BellRing,
    [AlertTimelineEntryKind.Superseded]: BellOff,
    [AlertTimelineEntryKind.SupersessionEnded]: BellRing,
    [AlertTimelineEntryKind.SupersederUnheard]: BellRing,
    [AlertTimelineEntryKind.Seen]: Eye,
    [AlertTimelineEntryKind.Shown]: Tv,
    [AlertTimelineEntryKind.Undelivered]: Unplug,
  };
</script>

{#if timeline?.length}
  <div class={cn("text-xs", className)} data-testid="alert-timeline">
    <Collapsible.Root>
      <Collapsible.Trigger class="group flex items-center gap-1">
        <ChevronRight
          class="size-3 shrink-0 text-muted-foreground transition-transform group-data-[state=open]:rotate-90"
          aria-hidden="true"
        />
        <span class="text-muted-foreground group-hover:text-foreground">Timeline</span>
        <span class="tabular-nums text-muted-foreground">({timeline.length})</span>
      </Collapsible.Trigger>
      <Collapsible.Content>
        <ol class="mt-1 space-y-1 border-l pl-3">
          {#each timeline as entry, i (i)}
            {@const Icon = icons[entry.kind ?? AlertTimelineEntryKind.Seen]}
            <li class="flex items-start gap-2">
              <Icon class="mt-0.5 size-3 shrink-0 text-muted-foreground" aria-hidden="true" />
              <span class="min-w-0 flex-1">{timelineEntryText(entry, formatTime)}</span>
              <time class="shrink-0 tabular-nums text-muted-foreground" datetime={entry.at}>
                {formatTime(entry.at)}
              </time>
            </li>
          {/each}
        </ol>
      </Collapsible.Content>
    </Collapsible.Root>
  </div>
{/if}
