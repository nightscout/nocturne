<script lang="ts">
  import { requireInstallGuide } from "../guide.svelte.js";

  const guide = requireInstallGuide();
  import EnvFileGenerator from "../../EnvFileGenerator.svelte";
</script>

<p class="text-muted-foreground mb-4">
  This page made a file in your browser, with a new random value for each key and password. The
  values do not leave your browser. Download the file and keep a copy.
  {#if guide.inSetupGuide}
    You enter these values in Portainer later.
  {:else}
    Step 2 uses these values.
  {/if}
</p>
<EnvFileGenerator />
