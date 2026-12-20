<script lang="ts">
  import { pastHydration, rendersServerHtml } from "./server-rendered.svelte.js";

  const server = rendersServerHtml();
  const past = pastHydration();
  // What the component rendered with, before its mount.
  const first = past.current;
</script>

<span data-testid="probe" data-server={server} data-first={first} data-past={past.current}></span>
