<script lang="ts">
  import Domain from "../Domain.svelte";
  import { getInstallGuide } from "../guide.svelte.js";
  import More from "../More.svelte";
  import DnsDuckDns from "./dns-duckdns.svx";
  import DnsOwn from "./dns-own.svx";
  import HttpsOptions from "./https-options.svx";
  import OtherHttps from "./other-https.svx";

  // A markdown page has no guide.
  const guide = getInstallGuide();
</script>

{#if guide?.inSetupGuide}
  <ol>
    <li>
      On the <strong>Configuration</strong> tab of the app, set <strong>Domain</strong> to
      <Domain />. For HTTPS, select <code>lets_encrypt</code>.
    </li>
    <li>Select <strong>Save</strong>.</li>
  </ol>
  <More title="Other ways to serve HTTPS">
    <HttpsOptions />
    <OtherHttps />
  </More>
{:else}
  <HttpsOptions />
  <DnsDuckDns />
  <DnsOwn />
  <OtherHttps />
{/if}
