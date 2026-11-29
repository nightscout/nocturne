<script lang="ts">
  import {
    NotificationUrgency,
    TenantOverviewAttentionKind,
    type TenantOverviewItem,
  } from "@nocturne/api-client";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import Bell from "@lucide/svelte/icons/bell";
  import Lock from "@lucide/svelte/icons/lock";
  import { activeAlertPhrase } from "./attention-phrases.svelte.js";

  interface Props {
    person: TenantOverviewItem;
  }

  const { person }: Props = $props();

  const count = $derived(person.activeAlertCount);
  const reason = $derived(
    person.attention?.find(
      (reason) => reason.kind === TenantOverviewAttentionKind.ActiveAlert
    )
  );
  const level = $derived(reason?.level);
  const label = $derived(reason ? activeAlertPhrase(reason, person) : undefined);
  const variant = $derived.by(() => {
    switch (level) {
      case NotificationUrgency.Urgent:
        return "severity-urgent" as const;
      case NotificationUrgency.Hazard:
        return "severity-hazard" as const;
      case NotificationUrgency.Warn:
        return "severity-warn" as const;
      case NotificationUrgency.Info:
        return "severity-info" as const;
      default:
        return "secondary" as const;
    }
  });
</script>

{#if count == null}
  <span
    role="img"
    title="You do not have access to this person's alerts"
    aria-label="You do not have access to this person's alerts"
    class="relative inline-flex text-muted-foreground"
  >
    <Lock class="size-4" aria-hidden="true" />
  </span>
{:else if count > 0}
  <Badge {variant} class="relative shrink-0" data-testid="alert-badge" title={label}>
    <Bell aria-hidden="true" />
    {#if label}
      <span class="sr-only">{label}</span>
      <span aria-hidden="true">{count}</span>
    {:else}
      <span class="sr-only">Active alerts:</span>
      {count}
    {/if}
  </Badge>
{/if}
