<script lang="ts" generics="T extends string">
  import type { Snippet } from "svelte";
  import type { DocsChoice } from "./choice.svelte.js";

  interface Props {
    choice: DocsChoice<T>;
    /** The values this content is for. It is hidden when the reader chose another one. */
    values: T | readonly T[];
    /** Names the values while the page shows the content for all of them. */
    label: string;
    children: Snippet;
  }

  let { choice, values, label, children }: Props = $props();
</script>

{#if choice.shows(values)}
  <div class={choice.current === null ? "[&>p:first-child+*]:mt-0" : undefined}>
    {#if choice.current === null}
      <p class="not-prose mt-6 mb-2 text-sm font-semibold text-muted-foreground">{label}</p>
    {/if}
    {@render children()}
  </div>
{/if}
