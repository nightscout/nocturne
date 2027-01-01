<script lang="ts">
  import type { Snippet } from "svelte";
  import * as RadioGroup from "#lib/components/ui/radio-group/index.js";
  import { cn } from "#lib/utils/index.js";
  import ChoiceWash from "./ChoiceWash.svelte";

  interface Props {
    value: string;
    children: Snippet;
    class?: string;
    /** Fills the chosen card with the fixed picture; see `still` of ChoiceWash. */
    stillWash?: boolean;
    [key: string]: unknown;
  }

  let { value, children: content, class: className, stillWash = false, ...rest }: Props = $props();
</script>

<!--
  A large radio card. The chosen card is filled with a watercolour wash under its copy; the border
  and the dot carry the choice on their own where the wash cannot be drawn.
-->
<RadioGroup.Card {value} class={cn("isolate overflow-hidden", className)} {...rest}>
  {#snippet children({ checked })}
    <ChoiceWash name={value} selected={checked} still={stillWash} />
    <span
      aria-hidden="true"
      data-choice-dot
      class="absolute right-4 top-4 block size-5 rounded-full border-2 transition-colors {checked
        ? 'border-primary bg-primary inset-ring-4 inset-ring-card forced-colors:bg-system-text forced-colors:bg-clip-content forced-colors:p-0.75'
        : 'border-control'}"
    ></span>
    <!-- Muted copy over the wash falls below 4.5:1, so the chosen card sets it in the foreground. -->
    <span class="relative w-full {checked ? '[--muted-foreground:var(--foreground)]' : ''}">
      {@render content()}
    </span>
  {/snippet}
</RadioGroup.Card>
