<script lang="ts">
  import type { Snippet } from "svelte";

  interface Props {
    size?: "default" | "lead";
    id?: string;
    children: Snippet;
  }

  let { size = "default", id = "guide-heading", children }: Props = $props();
</script>

<!-- Each screen moves the focus here, so a screen reader starts at the new heading. -->
<h1
  {id}
  data-guide-heading
  tabindex="-1"
  class="scroll-mt-24 text-balance wrap-anywhere font-bold tracking-tight text-foreground outline-none {size ===
  'lead'
    ? 'text-headline'
    : 'text-2xl sm:text-3xl'}"
>
  {@render children()}
</h1>
