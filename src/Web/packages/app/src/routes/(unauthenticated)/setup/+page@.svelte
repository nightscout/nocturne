<script lang="ts">
  import { page } from "$app/state";
  import SetupWizard from "./SetupWizard.svelte";
  import SetupClosed from "./SetupClosed.svelte";
  import SetupHub from "./hub/SetupHub.svelte";
</script>

{#if page.data?.hub}
  <SetupHub />
{:else if page.data?.closed}
  <SetupClosed />
{:else}
  <SetupWizard />
{/if}
