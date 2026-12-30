<script lang="ts">
  import { requireInstallGuide } from "../guide.svelte.js";
  import HomeRecords from "../HomeRecords.svelte";

  const guide = requireInstallGuide();
</script>

<ol>
  <li>
    On your router, forward ports <strong>80</strong> and <strong>443</strong> to Home Assistant.
  </li>
  {#if !guide.duckDns}
    <li><HomeRecords /></li>
  {/if}
</ol>
