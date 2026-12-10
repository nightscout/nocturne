<!-- The public year-in-review shell: dark, with no app chrome and nothing loaded from another site. -->
<script lang="ts">
  import type { Snippet } from "svelte";

  let { children }: { children: Snippet } = $props();
</script>

<div class="dark min-h-dvh bg-background text-foreground">
  {@render children()}
</div>
