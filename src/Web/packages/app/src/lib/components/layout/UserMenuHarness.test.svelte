<script lang="ts">
  import * as Sidebar from "#lib/components/ui/sidebar/index.js";
  import UserMenu from "./UserMenu.svelte";
</script>

<Sidebar.Provider>
  <Sidebar.Menu>
    <UserMenu
      user={{ subjectId: "guest-1", name: "Guest user", roles: [], permissions: [] }}
      isGuestSession
    />
  </Sidebar.Menu>
</Sidebar.Provider>
