<script lang="ts">
  import Layout from "./+layout.svelte";
  import StaffPage from "./+page.svelte";
  import PeoplePage from "./people/+page.svelte";
  import GroupsPage from "./groups/+page.svelte";

  let { tab = "staff" }: { tab?: "staff" | "people" | "groups" } = $props();
</script>

<Layout>
  {#if tab === "people"}
    <PeoplePage />
  {:else if tab === "groups"}
    <GroupsPage />
  {:else}
    <StaffPage />
  {/if}
</Layout>
