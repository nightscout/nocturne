<script lang="ts">
  import SystemRequirements from "../../SystemRequirements.svelte";
  import YouNeed from "../YouNeed.svelte";
</script>

<YouNeed class="text-muted-foreground mb-2" />
<ul class="list-disc list-inside space-y-2 text-muted-foreground mb-4">
  <li>
    A Linux server where you can run commands as root. A VPS, a home server, or a Raspberry Pi 4 or
    newer with a 64-bit system is sufficient. Ubuntu and Debian are the usual selection. The server
    must use systemd.
  </li>
  <li>
    A domain name. Nocturne gives each site its own subdomain, so the DNS provider must support
    wildcard records. If you do not have a domain, a free one from DuckDNS is sufficient.
  </li>
  <li>
    Ports <strong>80</strong> and <strong>443</strong> open from the internet to the server. On a
    home network, forward the two ports on your router to the server.
  </li>
</ul>
<SystemRequirements />
