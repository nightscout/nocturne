<script lang="ts">
  import HomeRecords from "../HomeRecords.svelte";
  import { requireInstallGuide } from "../guide.svelte.js";
  import More from "../More.svelte";
  import ConnectProxy from "./connect-proxy.svx";

  const guide = requireInstallGuide();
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
    <li><HomeRecords /></li>
  {/if}
</ol>
<More title="If you use your own reverse proxy"><ConnectProxy /></More>
