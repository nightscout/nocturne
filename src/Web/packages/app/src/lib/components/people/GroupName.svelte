<script lang="ts">
  import type { StaffGroup } from "@nocturne/api-client";

  const { group }: { group: StaffGroup } = $props();
</script>

<span>{group.name}</span>
{#if group.sharesName}
  <span aria-hidden="true">·</span>
  <span>{group.teamName}</span>
{/if}
