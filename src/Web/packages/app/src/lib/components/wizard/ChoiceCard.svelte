<script lang="ts">
  import type { Snippet } from "svelte";
  import { seedFromName } from "water-ui";
  import * as RadioGroup from "#lib/components/ui/radio-group/index.js";
  import { cn } from "#lib/utils/index.js";
  import { washInterior } from "#lib/watercolour-wash.js";
  import { stillArtwork } from "#lib/watercolour-deferral.svelte.js";

  interface Props {
    value: string;
    children: Snippet;
    class?: string;
    [key: string]: unknown;
  }

  let { value, children: content, class: className, ...rest }: Props = $props();

  // Absolutely positioned behind the copy, so the card lays out the same before it arrives.
  const artwork = stillArtwork(() => import("#lib/watercolour/artwork.js"));
</script>

<!--
  A large radio card. The chosen card is filled with a watercolour wash under its copy; the border
  and the dot carry the choice on their own where the wash cannot be drawn.
-->
<RadioGroup.Card {value} class={cn("isolate overflow-hidden", className)} {...rest}>
  {#snippet children({ checked })}
    {#if checked && artwork.component}
      <span
        aria-hidden="true"
        data-choice-wash
        class="pointer-events-none absolute inset-0 opacity-60 dark:opacity-30"
      >
        <artwork.component
          artwork="wash"
          palette="water"
          seed={seedFromName(value)}
          fit="fill"
          crop={washInterior}
          class="size-full"
        />
      </span>
    {/if}
    <span
      aria-hidden="true"
      data-choice-dot
      class="absolute right-4 top-4 block size-5 rounded-full border-2 transition-colors {checked
        ? 'border-primary bg-primary inset-ring-4 inset-ring-card'
        : 'border-border'}"
    ></span>
    <!-- Muted copy over the wash falls below 4.5:1, so the chosen card sets it in the foreground. -->
    <span class="relative w-full {checked ? '[--muted-foreground:var(--foreground)]' : ''}">
      {@render content()}
    </span>
  {/snippet}
</RadioGroup.Card>
