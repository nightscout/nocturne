<script lang="ts">
  import ChevronRight from "@lucide/svelte/icons/chevron-right";
  import type { Picture } from "./types.js";

  interface Props {
    picture: Extract<Picture, { kind: "path" }>;
  }

  let { picture }: Props = $props();
</script>

<figure class="m-0 max-w-md">
  <div class="rounded-xl border border-border bg-card p-4">
    <p class="text-sm text-muted-foreground">{picture.app}</p>
    <ol class="mt-2 flex list-none flex-wrap items-center gap-x-1 gap-y-2 p-0">
      {#each picture.path as part, index (part)}
        <li class="flex items-center gap-1">
          {#if index > 0}
            <ChevronRight class="size-4 text-muted-foreground" aria-hidden="true" />
          {/if}
          <span
            class="font-medium {index === picture.path.length - 1
              ? 'text-foreground'
              : 'text-muted-foreground'}"
          >
            {part}
          </span>
        </li>
      {/each}
    </ol>
    {#if picture.fields}
      <dl class="mt-4 space-y-3 border-t border-border pt-4">
        {#each picture.fields as field (field.label)}
          <div>
            <dt class="text-sm text-muted-foreground">{field.label}</dt>
            <dd class="wrap-anywhere">{field.value}</dd>
          </div>
        {/each}
      </dl>
    {/if}
  </div>
  <figcaption class="mt-2 text-xs text-muted-foreground">
    A drawing of the menu, not the real screen. Your version can be different.
  </figcaption>
</figure>
