<script lang="ts">
  import { notAvailableText } from "#lib/utils/access-text.svelte.js";

  interface Props {
    refused: boolean;
    failed: boolean;
    empty: string;
    class?: string;
  }

  const { refused, failed, empty, class: className }: Props = $props();
</script>

<span class={className}>
  {refused ? notAvailableText() : failed ? "Could not load the glucose readings." : empty}
</span>
