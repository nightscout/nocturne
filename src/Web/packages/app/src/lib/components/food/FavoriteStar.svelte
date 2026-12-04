<script lang="ts">
  import { Key } from "@nocturne/ui/keys";
  import Star from "@lucide/svelte/icons/star";
  import { Toggle } from "#lib/components/ui/toggle/index.js";

  interface Props {
    favorite: boolean;
    busy: boolean;
    ontoggle: () => void;
  }

  const { favorite, busy, ontoggle }: Props = $props();
</script>

<Toggle
  type="button"
  bind:pressed={() => favorite, () => {}}
  onPressedChange={ontoggle}
  disabled={busy}
  variant="default"
  size="icon-xs"
  aria-label={favorite ? "Remove from favorites" : "Add to favorites"}
  onclick={(e: MouseEvent) => e.stopPropagation()}
  onkeydown={(e: KeyboardEvent) => {
    if (e.key === Key.Enter || e.key === Key.Space) e.stopPropagation();
  }}
>
  <Star
    class="size-3.5 {favorite ? 'text-favorite' : ''}"
    fill={favorite ? "currentColor" : "none"}
  />
</Toggle>
