<script lang="ts">
  import CodeBlock from "../../CodeBlock.svelte";
  import StepLink from "../StepLink.svelte";
  import { requireInstallGuide } from "../guide.svelte.js";

  const guide = requireInstallGuide();
  // @wc-ignore
  const dnsRecords = $derived(
    `${guide.commandHost}      A   <the IP address of your server>\n*.${guide.commandHost}    A   <the IP address of your server>`
  );
</script>

{#if !guide.host || guide.duckDns}
  <p class="text-muted-foreground {guide.duckDns ? 'mb-8' : 'mb-4'}">
    {#if !guide.host}<strong class="text-foreground">A domain under duckdns.org:</strong>{/if}
    Do nothing here. The installer sets the record when you give it your DuckDNS token in
    <StepLink to="step-2">Step 2</StepLink>.
  </p>
{/if}
{#if !guide.duckDns}
  <p class="text-muted-foreground mb-4">
    {#if !guide.host}<strong class="text-foreground">Any other domain:</strong>{/if}
    Create two <strong>A</strong> records at your domain provider. Your server provider shows the
    public IP address of the server.
  </p>
  <CodeBlock code={dnsRecords} class="mb-4" />
  <p class="text-muted-foreground mb-8">
    The second one is a wildcard. It makes every site's subdomain resolve without a record each. If
    you use Cloudflare, leave the proxy off for both records, shown as a gray cloud. Cloudflare's
    proxy cannot carry the certificates Nocturne issues for its own subdomains. You can also do this
    step later: the installer shows the two records with the address that it found, and waits for
    them.
  </p>
{/if}
