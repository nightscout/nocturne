<!--
  A roster row's person: the name as the link that opens them (PersonSelect), the flag and alert marks beside it, and
  the live reasons under it. The marks are buttons, so they sit outside the link; the reasons are not positioned, so
  a click on them falls through to the link's stretch.
-->
<script lang="ts">
  import type { TenantOverviewItem } from "@nocturne/api-client";
  import AttentionReasons from "./AttentionReasons.svelte";
  import FlagTrigger from "./FlagTrigger.svelte";
  import LimitedData from "./LimitedData.svelte";
  import PersonAlerts from "./PersonAlerts.svelte";
  import PersonSelect from "./PersonSelect.svelte";
  import { personName } from "./person.js";

  interface Props {
    person: TenantOverviewItem;
    /** The active alerts beside the name, for a row with no column for them. */
    alerts?: boolean;
    /** With `alerts`, also the lock that says the viewer has no access to the person's alerts. */
    alertsLock?: boolean;
    /** The limited data mark beside the name, for a row with no column that carries it. */
    limitedData?: boolean;
  }

  const { person, alerts = false, alertsLock = false, limitedData = false }: Props = $props();

  const name = $derived(personName(person));
</script>

<div class="min-w-0 space-y-0.5">
  <div class="flex min-w-0 items-center gap-1">
    <PersonSelect {person} class="min-w-0">
      <p class="relative truncate text-sm font-medium" title={name}>{name}</p>
    </PersonSelect>
    <FlagTrigger {person} />
    {#if
      alerts &&
      ((person.activeAlertCount ?? 0) > 0 || (alertsLock && person.activeAlertCount == null))
    }
      <PersonAlerts {person} />
    {/if}
    {#if limitedData}
      <LimitedData iconOnly />
    {/if}
  </div>
  <AttentionReasons {person} row />
</div>
