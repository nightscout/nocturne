<script lang="ts">
  import CodeBlock from "../../CodeBlock.svelte";
  import { requireInstallGuide } from "../guide.svelte.js";
  import More from "../More.svelte";
  import ConnectProxy from "./connect-proxy.svx";

  const guide = requireInstallGuide();
  // @wc-ignore
  const dnsRecords = $derived(
    `${guide.commandHost}      A   <your public IP address>\n*.${guide.commandHost}    A   <your public IP address>`
  );
</script>

<ol>
  <li>
    On your router, make a DHCP reservation for the container. It then keeps the IP address that the
    installer showed.
  </li>
  <li>
    On your router, forward ports <strong>80</strong> and <strong>443</strong> to that IP address.
  </li>
  {#if !guide.duckDns}
    <li>
      At your domain provider, create two <strong>A</strong> records. Both point at the public IP
      address of your home network:
      <CodeBlock code={dnsRecords} class="mt-3" />
    </li>
  {/if}
</ol>
<More title="If you use your own reverse proxy"><ConnectProxy /></More>
