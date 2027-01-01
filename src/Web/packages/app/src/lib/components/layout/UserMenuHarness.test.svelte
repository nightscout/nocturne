<script lang="ts">
  import type { ComponentProps } from "svelte";
  import * as Sidebar from "#lib/components/ui/sidebar/index.js";
  import UserMenu from "./UserMenu.svelte";

  const menu: ComponentProps<typeof UserMenu> = $props();
</script>

<Sidebar.Provider>
  <Sidebar.Menu>
    <UserMenu {...menu} />
  </Sidebar.Menu>
</Sidebar.Provider>
