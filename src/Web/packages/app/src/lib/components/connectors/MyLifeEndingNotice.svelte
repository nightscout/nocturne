<script lang="ts">
  import * as Alert from "#lib/components/ui/alert/index.js";
  import CloudOff from "@lucide/svelte/icons/cloud-off";

  interface Props {
    /**
     * The id of the "Fill in missing history" card on this page. Null when this reader does not get
     * the card, and left out during setup.
     */
    historyCardId?: string | null;
  }

  let { historyCardId }: Props = $props();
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
        Copy your older history while mylife Cloud answers. After that, you cannot get it.
        {#if historyCardId}
          Go to <a href="#{historyCardId}" class="underline">Fill in missing history</a> on this
          page.
        {:else if historyCardId === null}
          Ask an owner of this site to open this page and use "Fill in missing history".
        {:else}
          After you connect, open mylife in the connector settings and go to "Fill in missing
          history".
        {/if}
      </p>
      <p>
        To get new data from CamAPS FX after the end, send it to Glooko and use the Glooko
        connector. Data from Glooko arrives about 2 hours late, so alerts on it are late too. It
        does not show how much insulin is in the reservoir, or the level of the pump battery. To get
        sensor readings, open "Advanced" in the settings of the Glooko connector. Then turn on
        "Include CGM backfill".
      </p>
    </div>
  </Alert.Description>
</Alert.Root>
