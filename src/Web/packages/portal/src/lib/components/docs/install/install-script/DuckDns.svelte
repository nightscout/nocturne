<script lang="ts">
  import DuckDnsSteps from "../DuckDnsSteps.svelte";
  import { requireInstallGuide } from "../guide.svelte.js";
  import StepLink from "../StepLink.svelte";

  const guide = requireInstallGuide();
</script>

<DuckDnsSteps />
<p class="text-muted-foreground mb-8">
  {#if guide.duckDns && guide.inSetupGuide}
    Keep the token ready. You enter it in the installer on the next screen.
  {:else if guide.duckDns}
    The installer uses the token in <StepLink to="step-2">Step 2</StepLink>.
  {:else if guide.inSetupGuide}
    Then enter your domain at the top of this page. If you already own a domain, enter that domain
    instead and ignore this section.
  {:else}
    Then enter your domain in the docs menu. If you already own a domain, enter that domain instead
    and ignore this section.
  {/if}
</p>
