<script lang="ts">
  import Domain from "../Domain.svelte";
  import { getInstallGuide } from "../guide.svelte.js";
  import More from "../More.svelte";
  import RunCommand from "./run-command.svx";
  import RunResult from "./run-result.svx";
  import RunSettings from "./run-settings.svx";

  // A markdown page has no guide.
  const guide = getInstallGuide();
</script>

<RunCommand />
{#if guide?.inSetupGuide}
  <p>Give these answers:</p>
  <ol>
    <li><strong>Domain</strong>: <Domain /></li>
    <li><strong>HTTPS</strong>: Nocturne serves HTTPS.</li>
    {#if guide.duckDns}
      <li><strong>DuckDNS token</strong>: paste the token that you copied.</li>
    {/if}
    <li><strong>Container settings</strong>: select <strong>Yes</strong> to use the defaults.</li>
  </ol>
{/if}
<More title="All the settings, and what the installer does">
  <RunSettings />
  <RunResult />
</More>
