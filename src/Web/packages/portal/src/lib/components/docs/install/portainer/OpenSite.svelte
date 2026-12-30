<script lang="ts">
  import ClaimNow from "../ClaimNow.svelte";
  import SiteLink from "../SiteLink.svelte";
</script>

<p class="text-muted-foreground mb-4">
  In Portainer, go to your <strong class="text-foreground">nocturne</strong> stack. Make sure that
  all containers show as <strong class="text-foreground">Running</strong>. Select any container to
  view its logs and check for errors.
</p>
<p class="text-muted-foreground mb-4">
  Then open <SiteLink />. The bundled Caddy proxy obtains Let's Encrypt TLS certificates
  automatically, with no certificate files to manage. Each site's subdomain gets its own certificate
  on demand the first time it is visited.
</p>
<ClaimNow />
