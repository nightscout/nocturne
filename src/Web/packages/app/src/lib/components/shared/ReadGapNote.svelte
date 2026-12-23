<script lang="ts">
  import { cn } from "#lib/utils/index.js";
  import { readGapText } from "#lib/utils/read-gap-text.svelte.js";

  interface Props {
    class?: string;
  }

  const { class: className }: Props = $props();
</script>

<p role="status" class={cn("text-xs text-destructive", className)}>{readGapText()}</p>
