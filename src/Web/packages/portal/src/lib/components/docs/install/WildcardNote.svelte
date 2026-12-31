<script lang="ts">
  import type { Snippet } from "svelte";

  let { children }: { children?: Snippet } = $props();
</script>

<p class="text-muted-foreground mb-8">
  The second one is a wildcard. It makes every site's subdomain resolve without a record each. If
  you use Cloudflare, leave the proxy off for both records, shown as a gray cloud. Cloudflare's
  proxy cannot carry the certificates Nocturne issues for its own subdomains.
  {@render children?.()}
</p>
