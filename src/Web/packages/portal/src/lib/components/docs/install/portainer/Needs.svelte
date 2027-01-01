<script lang="ts">
  import Domain from "../Domain.svelte";
  import YouNeed from "../YouNeed.svelte";
</script>

<YouNeed class="text-muted-foreground mb-2" />
<ul class="list-disc list-inside space-y-2 text-muted-foreground mb-8">
  <li>A running Portainer instance (Community or Business Edition)</li>
  <li>Docker Engine 24+ and Docker Compose 2.23.1+</li>
  <li>
    A domain with a DNS <strong>A</strong> record for <Domain /> that points at your server. To run
    more than one site, add a wildcard <strong>A</strong> record for <Domain prefix="*." /> also.
  </li>
  <li>
    Ports <strong>80</strong> and <strong>443</strong> open to the internet for automatic TLS
    certificates.
  </li>
</ul>
