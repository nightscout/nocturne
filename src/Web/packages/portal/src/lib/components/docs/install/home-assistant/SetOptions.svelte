<script lang="ts">
  import Domain from "../Domain.svelte";
  import { getInstallGuide } from "../guide.svelte.js";
  import More from "../More.svelte";
  import DnsRecords from "./dns-records.svx";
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
    <li>
      On your router, forward ports <strong>80</strong> and <strong>443</strong> to Home Assistant.
    </li>
    <li>Select <strong>Save</strong>.</li>
  </ol>
  <DnsRecords />
  <More>
    <HttpsOptions />
    <OtherHttps />
  </More>
{:else}
  <HttpsOptions />
  <DnsRecords />
  <OtherHttps />
{/if}
