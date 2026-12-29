<script lang="ts">
  import CopyButton from "./CopyButton.svelte";

  interface Props {
    code: string;
    class?: string;
    maxHeight?: string;
    /** A page that tells the reader to copy the code shows a button with a label below it. */
    copy?: "icon" | "labeled";
  }

  let { code, class: className = "", maxHeight, copy = "icon" }: Props = $props();
</script>

<div class="relative group rounded-lg bg-muted/50 border border-border/60 {className}">
  {#if copy === "icon"}
    <!-- Shown at rest where nothing can hover (touch screens), and to a keyboard. -->
    <div
      class="absolute right-2 top-2 transition-opacity [@media(hover:hover)]:opacity-0 group-hover:opacity-100 group-focus-within:opacity-100"
    >
      <CopyButton text={code} />
    </div>
  {/if}
  <pre
    class="p-3 text-sm max-h-(--code-max-h) {copy === 'labeled'
      ? 'whitespace-pre-wrap wrap-anywhere'
      : 'overflow-x-auto'}"
    style:--code-max-h={maxHeight}
  ><code>{code}</code></pre>
  {#if copy === "labeled"}
    <div class="border-t border-border/60 p-2"><CopyButton text={code} labeled /></div>
  {/if}
</div>
