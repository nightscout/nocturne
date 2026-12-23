<script lang="ts">
  import Plus from "@lucide/svelte/icons/plus";

  interface Props {
    position: "top" | "bottom";
    isActive: boolean;
    onDragOver: (e: DragEvent) => void;
    onDragLeave: () => void;
    onDrop: (e: DragEvent) => void;
  }

  let { position, isActive, onDragOver, onDragLeave, onDrop }: Props = $props();

  const label = $derived(position === "top" ? "New row at the top" : "New row at the bottom");
</script>

<div
  class="flex h-8 w-full items-center justify-center rounded-lg border border-dashed border-white/20 text-white/30 transition-colors {isActive
    ? 'border-primary bg-primary/20'
    : 'hover:border-white/40 hover:text-white/50'}"
  ondragover={onDragOver}
  ondragleave={onDragLeave}
  ondrop={onDrop}
  role="group"
  aria-label={label}
>
  <Plus class="size-4" />
  <span class="ml-1 text-xs">{label}</span>
</div>
