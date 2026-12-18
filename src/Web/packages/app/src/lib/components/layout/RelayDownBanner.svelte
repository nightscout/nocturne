<script lang="ts">
  import RadioTower from "@lucide/svelte/icons/radio-tower";
  import { Banner } from "#lib/components/ui/banner/index.js";
  import { relayFallbackText, relayHoldText } from "#lib/components/alerts/relayText.svelte.js";
  import type { RelayAlertStatusResponse } from "#lib/api/index.js";

  interface Props {
    status: RelayAlertStatusResponse;
  }

  let { status }: Props = $props();
</script>

{#if status.show}
  <Banner variant="warning" data-testid="relay-down-banner">
    <div class="flex items-start gap-2">
      <RadioTower class="mt-0.5 h-4 w-4 shrink-0" />
      <div class="space-y-0.5">
        <p class="font-medium">Alerts that go through Nocturne Relay are not sent</p>
        <p>
          {relayHoldText(status.hold, status.since)}
          {relayFallbackText(status.fallbackChannels)}
        </p>
      </div>
    </div>
  </Banner>
{/if}
