<!--
  The content wrapper of a report page. Its padding, width cap and print padding are what a printed report is
  measured against, so the reports layout and the print test harness both render it.
-->
<script lang="ts">
  import type { Snippet } from "svelte";

  let { padded, children }: { padded: boolean; children: Snippet } = $props();
</script>

<div
  class={padded
    ? "relative mx-auto w-full max-w-7xl p-3 @md:p-6 print:max-w-none print:p-3"
    : "relative"}
>
  {@render children()}
</div>
