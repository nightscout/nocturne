<script lang="ts">
  import { requireInstallGuide } from "../guide.svelte.js";
  import DnsOwn from "./dns-own.svx";

  const guide = requireInstallGuide();
</script>

<p>On your router, forward ports <strong>80</strong> and <strong>443</strong> to Home Assistant.</p>
{#if !guide.duckDns}<DnsOwn />{/if}
