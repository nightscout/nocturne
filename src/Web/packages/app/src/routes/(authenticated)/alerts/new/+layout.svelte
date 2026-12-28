<script lang="ts">
  import type { Snippet } from "svelte";
  import { resolve } from "$app/paths";
  import { page } from "$app/state";
  import { canChangeAlertRules } from "#lib/authorization/alert-rules.js";
  import { DeadEndCard } from "#lib/components/shared/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import ShieldAlert from "@lucide/svelte/icons/shield-alert";

  const { children }: { children: Snippet } = $props();

  const canChange = $derived(canChangeAlertRules(page.data.effectivePermissions));
</script>

<svelte:head>
  {#if !canChange}
    <title>New alert · Nocturne</title>
  {/if}
</svelte:head>

{#if canChange}
  {@render children()}
{:else}
  <DeadEndCard icon={ShieldAlert} title="Access denied">
    <p>You cannot add an alert. Adding an alert needs the alerts.readwrite permission.</p>
    <Button variant="outline" href={resolve("/(authenticated)/alerts")}>Back to alerts</Button>
  </DeadEndCard>
{/if}
