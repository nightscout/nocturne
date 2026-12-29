<script lang="ts">
  import More from "../More.svelte";
  import Afterwards from "./Afterwards.svelte";
  import CodeBlock from "../../CodeBlock.svelte";
  import { requireInstallGuide } from "../guide.svelte.js";

  const guide = requireInstallGuide();
  // @wc-ignore
  const dnsRecords = $derived(
    `${guide.commandHost}      A   <the IP address>\n*.${guide.commandHost}    A   <the IP address>`
  );
</script>

{#if !guide.host || guide.duckDns}
  <p class="text-muted-foreground {guide.duckDns ? 'mb-8' : 'mb-4'}">
    {#if !guide.host}<strong class="text-foreground">A domain under duckdns.org:</strong>{/if}
    Skip this step if you gave the installer a DuckDNS token. If you did not, sign in at
    duckdns.org. Put the IP address the script printed into the <strong>current ip</strong> box next
    to your name and select <strong>update ip</strong>.
  </p>
{/if}
{#if !guide.duckDns}
  <p class="text-muted-foreground mb-4">
    {#if !guide.host}<strong class="text-foreground">Any other domain:</strong>{/if}
    Create two <strong>A</strong> records at your domain provider, pointing at the IP address the
    script printed:
  </p>
  <CodeBlock code={dnsRecords} class="mb-4" />
  <p class="text-muted-foreground mb-8">
    The second one is a wildcard. It makes every site's subdomain resolve without a record each. If
    you use Cloudflare, leave the proxy off for both records, shown as a gray cloud. Cloudflare's
    proxy cannot carry the certificates Nocturne issues for its own subdomains.
  </p>
{/if}
{#if guide.inSetupGuide}
  <More title="Afterwards"><Afterwards /></More>
{/if}
