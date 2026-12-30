<script lang="ts">
  import DuckDnsSteps from "../DuckDnsSteps.svelte";
  import { requireInstallGuide } from "../guide.svelte.js";
  import StepRef from "../StepRef.svelte";

  const guide = requireInstallGuide();
</script>

<DuckDnsSteps />
<p class="text-muted-foreground mb-8">
  {#if guide.duckDns && guide.inSetupGuide}
    Keep the token ready. You enter it in the installer.
  {:else if guide.duckDns}
    The installer uses the token in <StepRef to="step-2" number={2} />.
  {:else if guide.inSetupGuide}
    Then enter your domain at the top of this page. If you already own a domain, enter that domain
    instead and ignore this section.
  {:else}
    Then enter your domain in the docs menu. If you already own a domain, enter that domain instead
    and ignore this section.
  {/if}
</p>
