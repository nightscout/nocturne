<script lang="ts">
  import { browser } from "$app/env";
  import { page } from "$app/state";
  import SetupWizard from "./SetupWizard.svelte";
  import SetupClosed from "./SetupClosed.svelte";
  import SetupHub from "./hub/SetupHub.svelte";
  import { reloadsSetupEnd } from "./setup-progress";

  // The end of setup is recorded while it is on screen, so a reload there gets the hub from the
  // server. The tab shows the end until the person goes on.
  let atEnd = $state(browser && page.data?.hub === true && reloadsSetupEnd());
</script>

{#if page.data?.hub && !atEnd}
  <SetupHub />
{:else if page.data?.closed}
  <SetupClosed />
{:else}
  <SetupWizard onAtEnd={(now) => (atEnd = now)} />
{/if}
