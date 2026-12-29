<script lang="ts">
  import Account from "./Account.svelte";
</script>

<ul class="list-disc list-inside space-y-2 text-muted-foreground mb-8">
  <li>
    <Account />
  </li>
  <li>
    A domain name. Nocturne gives every site its own subdomain, so the DNS provider must support
    wildcard records. If you do not have a domain, a free one from DuckDNS works well.
  </li>
</ul>
