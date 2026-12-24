<script lang="ts">
  import * as Alert from "#lib/components/ui/alert/index.js";
  import CloudOff from "@lucide/svelte/icons/cloud-off";

  /** `historyCardId` is the id of the "Fill in missing history" card, on a page that has it. */
  let { historyCardId }: { historyCardId?: string } = $props();
</script>

<Alert.Root data-testid="mylife-ending">
  <CloudOff class="h-4 w-4" />
  <Alert.Title>mylife Cloud ends</Alert.Title>
  <Alert.Description>
    <div class="space-y-2">
      <p>
        The end date is December 31, 2026 in Australia and Canada. For other countries, mylife says
        that the end is soon. This connector gets data for as long as mylife Cloud answers. The data
        that is already in Nocturne stays.
      </p>
      <p>
        Copy your older history before the end. After the end, you cannot get it from mylife Cloud.
        {#if historyCardId}
          Go to <a href="#{historyCardId}" class="underline">Fill in missing history</a> on this
          page.
        {:else}
          After you connect, open mylife in the connector settings and go to "Fill in missing
          history".
        {/if}
      </p>
      <p>
        To get new data from CamAPS FX after the end, send it to Glooko and use the Glooko
        connector. Data from Glooko arrives about 2 hours late, so alerts on it are late too. It
        does not include the reservoir or the pump battery. To get sensor readings, turn on "Include
        CGM backfill" in the settings of the Glooko connector.
      </p>
    </div>
  </Alert.Description>
</Alert.Root>
