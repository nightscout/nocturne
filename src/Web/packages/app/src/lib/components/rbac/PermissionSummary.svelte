<script lang="ts">
  import { scopeCategories } from "#lib/constants/scope-labels.svelte.js";
  import { levelsOf, rowState } from "./permission-categories.svelte";

  let { permissions = [] }: { permissions: string[] } = $props();

  const entries = $derived.by(() => {
    const categories = scopeCategories();
    const all = categories.filter((cat) => cat.full === "*" && permissions.includes("*"));
    const shown = all.length > 0 ? all : categories.filter((cat) => cat.group !== "oauth");
    return shown
      .map((cat) => ({ name: cat.label, level: rowState(levelsOf(cat), permissions).shown }))
      .filter(({ level }) => level.atoms.length > 0);
  });
</script>

{#if entries.length === 0}
  <p class="text-sm text-muted-foreground">No permissions granted by roles</p>
{:else}
  <div class="space-y-0.5">
    {#each entries as entry (entry.name)}
      <div class="flex items-center justify-between text-sm py-0.5">
        <span>{entry.name}</span>
        <span class="text-muted-foreground">{entry.level.label}</span>
      </div>
    {/each}
  </div>
{/if}
