<script lang="ts">
  import TriangleAlert from "@lucide/svelte/icons/triangle-alert";
  import { cn } from "#lib/utils/index.js";

  interface Props {
    message: string;
    compact?: boolean;
  }

  const { message, compact = false }: Props = $props();
</script>

<div
  role="status"
  class={cn(
    "flex flex-col items-center justify-center text-center text-destructive",
    compact ? "gap-1 px-4 py-3 text-xs" : "gap-2 px-6 py-10 text-sm"
  )}
>
  <TriangleAlert class={compact ? "size-5" : "size-8"} />
  <p>{message}</p>
</div>
