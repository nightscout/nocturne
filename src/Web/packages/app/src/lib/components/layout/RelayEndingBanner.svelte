<script lang="ts">
  import RadioTower from "@lucide/svelte/icons/radio-tower";
  import { Banner } from "#lib/components/ui/banner/index.js";
  import { formatLongDate } from "#lib/utils/formatting.js";
  import type { RelayNoticeResponse } from "#lib/api/index.js";

  interface Props {
    notice: RelayNoticeResponse;
  }

  let { notice }: Props = $props();

  const stopsOn = $derived(notice.graceUntil ? formatLongDate(notice.graceUntil) : null);
</script>

{#if notice.show}
  <Banner variant="warning" data-testid="relay-ending-banner">
    <div class="flex items-start gap-2">
      <RadioTower class="mt-0.5 h-4 w-4 shrink-0" />
      <div class="space-y-0.5">
        {#if notice.ended}
          <p class="font-medium">Nocturne Relay stopped</p>
          <p>
            The relay plan is not paid. Alerts that go through the relay are not sent. Pay for the
            plan in your Nocturne account, or send alerts through a different channel.
          </p>
        {:else if stopsOn}
          <p class="font-medium">Nocturne Relay stops on {stopsOn}</p>
          <p>
            The relay plan is not paid. On {stopsOn}, alerts that go through the relay stop. Pay for
            the plan in your Nocturne account before that date.
          </p>
        {:else}
          <p class="font-medium">A payment for Nocturne Relay failed</p>
          <p>
            The relay continues to send alerts for now. Pay for the plan in your Nocturne account.
            If the plan stays unpaid, alerts that go through the relay stop.
          </p>
        {/if}
      </div>
    </div>
  </Banner>
{/if}
