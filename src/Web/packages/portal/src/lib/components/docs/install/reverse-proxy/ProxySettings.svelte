<script lang="ts">
  import Caddy from "./caddy.svx";
  import Nginx from "./nginx.svx";

  let { id }: { id: "nginx" | "caddy" } = $props();

  const Settings = $derived({ nginx: Nginx, caddy: Caddy }[id]);
</script>

<!-- The page imports this one, because a page that a person can contribute to imports no markdown. -->
<Settings />
