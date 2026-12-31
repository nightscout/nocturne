<script lang="ts">
  import type { Snippet } from "svelte";

  interface Props {
    children: Snippet;
  }

  let { children }: Props = $props();
</script>

<article class="prose prose-neutral dark:prose-invert max-w-none">
  {@render children()}
</article>

<style>
  /* Markdown tables can hold long, unbreakable strings (callback URLs, paths).
       Let them scroll horizontally on narrow screens instead of forcing the
       whole page to overflow. */
  article.prose :global(table) {
    display: block;
    max-width: 100%;
    overflow-x: auto;
  }

  /* An inline URL or token has no break opportunity and would push the page sideways on a phone. */
  article.prose :global(:not(pre) > code) {
    overflow-wrap: anywhere;
  }

  /* Typography wraps inline code in literal backticks; the code tint already marks it. */
  article.prose :global(code::before),
  article.prose :global(code::after) {
    content: none;
  }
</style>
