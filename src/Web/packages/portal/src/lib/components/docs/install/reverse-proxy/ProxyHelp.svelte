<script lang="ts">
  import More from "../More.svelte";
  import Only from "../Only.svelte";
  import ProxySettings from "./ProxySettings.svelte";
</script>

<Only on="setup-guide">
  <p>
    Your proxy must also pass WebSocket connections, and its certificate must have all three names.
    Traefik sets the headers itself. In the settings below, use the address from above in place of
    <code>127.0.0.1:8080</code>.
  </p>
  <More title="Settings for nginx"><ProxySettings id="nginx" /></More>
  <More title="Settings for Caddy"><ProxySettings id="caddy" /></More>
</Only>
