<script lang="ts">
  import { cn } from "#lib/utils/index.js";
  import { notAvailableText } from "#lib/utils/access-text.svelte.js";

  interface Props {
    /** What was left out, where the rest is shown beside this. Without it, nothing is shown. */
    parts?: readonly string[];
    class?: string;
  }

  const { parts, class: className }: Props = $props();
</script>

<p class={cn("py-4 text-center text-xs text-muted-foreground", className)}>
  {notAvailableText(parts)}
</p>
