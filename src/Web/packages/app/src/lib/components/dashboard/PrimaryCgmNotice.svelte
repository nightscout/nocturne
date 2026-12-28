<script lang="ts">
  import { resolve } from "$app/paths";
  import { page } from "$app/state";
  import { satisfiesScope } from "#lib/authorization/scopes.js";
  import * as Alert from "#lib/components/ui/alert/index.js";
  import { PrimaryCgmState } from "#lib/api/index.js";
  import { keptSummary } from "#lib/stores/current-glucose-status.svelte.js";
  import { tryGetRealtimeStore } from "#lib/stores/realtime-store.svelte.js";
  import TriangleAlert from "@lucide/svelte/icons/triangle-alert";

  const realtimeStore = tryGetRealtimeStore();
  const notice = $derived((keptSummary() ?? realtimeStore?.firstSummary)?.primaryCgm);
  const canChoose = $derived(
    satisfiesScope(page.data.effectivePermissions ?? [], "devices.readwrite")
  );
  const devicesHref = resolve("/(authenticated)/settings/patient");
</script>

{#if notice?.state === PrimaryCgmState.NotSending}
  <Alert.Root variant="warning">
    <TriangleAlert />
    <Alert.Title>
      {#if notice.name}
        Primary CGM not sending: {notice.name}
      {:else}
        Primary CGM not sending
      {/if}
    </Alert.Title>
    <Alert.Description>
      It sent no usable reading in the last 12 minutes. Until it sends one, alerts and the current
      glucose use the newest reading of any CGM.
    </Alert.Description>
  </Alert.Root>
{:else if notice?.state === PrimaryCgmState.NotInUse}
  <Alert.Root variant="info">
    <TriangleAlert />
    <Alert.Title>
      {#if notice.name}
        Your primary CGM is not in use: {notice.name}
      {:else}
        The primary CGM is not in use
      {/if}
    </Alert.Title>
    <Alert.Description>
      <p>
        Alerts and the current glucose use the newest reading of any CGM.
        {#if canChoose}
          <a class="underline" href={devicesHref}>Choose the new primary CGM</a>
        {/if}
      </p>
    </Alert.Description>
  </Alert.Root>
{/if}
