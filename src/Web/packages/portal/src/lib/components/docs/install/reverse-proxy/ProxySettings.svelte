<script lang="ts">
  import Caddy from "./caddy.svx";
  import Nginx from "./nginx.svx";
  import Traefik from "./traefik.svx";

  let { id }: { id: "nginx" | "traefik" | "caddy" } = $props();

  const Settings = $derived({ nginx: Nginx, traefik: Traefik, caddy: Caddy }[id]);
</script>

<!-- The page imports this one, because a page that a person can contribute to imports no markdown. -->
<Settings />
