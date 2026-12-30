<script lang="ts">
  import { TenantPersonEntryKind, type TenantPersonEntry } from "@nocturne/api-client";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import * as Collapsible from "#lib/components/ui/collapsible/index.js";
  import {
    formatCarbDisplay,
    formatDateTime,
    formatInsulinDisplay,
    relativeAge,
  } from "#lib/utils/formatting.js";
  import ChevronRight from "@lucide/svelte/icons/chevron-right";
  import Lock from "@lucide/svelte/icons/lock";
  import { getReadState, serverNow } from "./read-state.js";

  interface Props {
    /** Null when the caller may not read this person's treatments. */
    entries: TenantPersonEntry[] | null | undefined;
  }

  const { entries }: Props = $props();

  const read = getReadState();
  // A kind this build does not know is not shown as one it does.
  const known = $derived(
    (entries ?? []).filter(
      (entry) =>
        entry.kind === TenantPersonEntryKind.Bolus || entry.kind === TenantPersonEntryKind.Carbs
    )
  );
</script>

{#if entries == null}
  <h3 class="text-sm font-semibold">Recent entries</h3>
  <p class="flex items-center gap-2 text-sm text-muted-foreground">
    <Lock class="size-4 shrink-0" aria-hidden="true" />
    You do not have access to this person's treatments.
  </p>
{:else if known.length === 0}
  <h3 class="text-sm font-semibold">Recent entries</h3>
  <p class="text-sm text-muted-foreground">No boluses or carbs in the last 24 hours.</p>
{:else}
  <Collapsible.Root>
    <h3 class="text-sm font-semibold">
      <Collapsible.Trigger>
        {#snippet child({ props }: { props: Record<string, unknown> })}
          <Button
            {...props}
            variant="ghost"
            size="sm"
            class="group w-full justify-start"
            data-testid="person-entries-trigger"
          >
            <ChevronRight
              class="size-4 shrink-0 text-muted-foreground transition-transform group-data-[state=open]:rotate-90"
              aria-hidden="true"
            />
            Recent entries
            <span
              class="font-normal text-muted-foreground tabular-nums"
              data-testid="person-entries-count"
            >
              {known.length}
            </span>
          </Button>
        {/snippet}
      </Collapsible.Trigger>
    </h3>
    <Collapsible.Content>
      <ul class="divide-y divide-border pt-2" data-testid="person-entries">
        {#each known as entry, index (index)}
          <li class="flex items-center gap-3 py-2">
            {#if entry.kind === TenantPersonEntryKind.Bolus}
              <Badge variant="entry-bolus" size="fixed">Bolus</Badge>
              {#if entry.units != null}
                <span class="text-sm font-medium tabular-nums">
                  {formatInsulinDisplay(entry.units)} U
                </span>
              {/if}
            {:else}
              <Badge variant="entry-carbs" size="fixed">Carbs</Badge>
              {#if entry.grams != null}
                <span class="text-sm font-medium tabular-nums">
                  {formatCarbDisplay(entry.grams)} g
                </span>
              {/if}
            {/if}
            <span
              class="ml-auto text-xs text-muted-foreground tabular-nums"
              title={formatDateTime(entry.timestamp)}
            >
              {relativeAge(entry.timestamp, { now: serverNow(read) })}
            </span>
          </li>
        {/each}
      </ul>
    </Collapsible.Content>
  </Collapsible.Root>
{/if}
