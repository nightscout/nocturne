<script lang="ts">
  import type { ComponentProps } from "svelte";
  import * as Sidebar from "#lib/components/ui/sidebar/index.js";
  import UserMenu from "./UserMenu.svelte";

  const props: ComponentProps<typeof UserMenu> = $props();
</script>

<Sidebar.Provider>
  <Sidebar.Menu>
    <UserMenu {...props} />
  </Sidebar.Menu>
</Sidebar.Provider>
