<script lang="ts">
  import More from "../More.svelte";
  import Only from "../Only.svelte";
  import ProxySettings from "./ProxySettings.svelte";
</script>

<Only on="setup-guide">
  <p>
    Your proxy must also pass WebSocket connections, and its certificate must have all three names.
    In the settings below, use the address from above in place of <code>127.0.0.1:8080</code>.
  </p>
  <More title="Settings for nginx"><ProxySettings id="nginx" /></More>
  <More title="Settings for Traefik">
    <p>
      Traefik cannot read these labels from another computer. Put the same rule and the same names
      into its own configuration, and send the requests to the address from above.
    </p>
    <ProxySettings id="traefik" />
  </More>
  <More title="Settings for Caddy"><ProxySettings id="caddy" /></More>
</Only>
