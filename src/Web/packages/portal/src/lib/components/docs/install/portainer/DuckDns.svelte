<script lang="ts">
  import CodeBlock from "../../CodeBlock.svelte";
  import DuckDnsSteps from "../DuckDnsSteps.svelte";
  import { requireInstallGuide } from "../guide.svelte.js";
  import WildcardNote from "../WildcardNote.svelte";

  const guide = requireInstallGuide();
  // @wc-ignore
  const records = $derived(
    `${guide.commandHost}      A   <the IP address of your server>\n*.${guide.commandHost}    A   <the IP address of your server>`
  );
</script>

{#if guide.inSetupGuide && guide.host && !guide.duckDns}
  <p class="text-muted-foreground mb-4">
    Create two <strong>A</strong> records at your domain provider. Your server provider shows the
    public IP address of the server.
  </p>
  <CodeBlock code={records} class="mb-4" />
  <WildcardNote />
{:else}
  <DuckDnsSteps installer={false} />
  <p class="text-muted-foreground mb-8">
    Then put the public IP address of your server into the <strong>current ip</strong> box next to
    your name, and select <strong>update ip</strong>.
  </p>
{/if}
