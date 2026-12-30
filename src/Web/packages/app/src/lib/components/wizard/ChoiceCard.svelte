<script lang="ts">
  import type { Snippet } from "svelte";
  import { Artwork, seedFromName } from "water-ui";
  import * as RadioGroup from "#lib/components/ui/radio-group/index.js";
  import { cn } from "#lib/utils/index.js";
  import { washInterior } from "#lib/watercolour-wash.js";
  import { incidentalWatercolour } from "#lib/watercolour-deferral.svelte.js";

  interface Props {
    value: string;
    children: Snippet;
    class?: string;
    [key: string]: unknown;
  }

  let { value, children: content, class: className, ...rest }: Props = $props();

  const wash = incidentalWatercolour();
</script>

<!--
  A large radio card. The chosen card is filled with a watercolour wash under its copy; the border
  and the dot carry the choice on their own where the wash cannot be drawn.
-->
<RadioGroup.Card {value} class={cn("isolate overflow-hidden", className)} {...rest}>
  {#snippet children({ checked })}
    {#if checked && wash.shown}
      <span
        aria-hidden="true"
        data-choice-wash
        class="pointer-events-none absolute inset-0 opacity-60 dark:opacity-30"
      >
        <Artwork
          artwork="wash"
          palette="water"
          seed={seedFromName(value)}
          fit="fill"
          crop={washInterior}
          class="watercolour-incidental size-full"
        />
      </span>
    {/if}
    <span
      aria-hidden="true"
      data-choice-dot
      class="absolute right-4 top-4 block size-5 rounded-full border-2 transition-colors {checked
        ? 'border-primary bg-primary inset-ring-4 inset-ring-card'
        : 'border-control'}"
    ></span>
    <!-- Muted copy over the wash falls below 4.5:1, so the chosen card sets it in the foreground. -->
    <span class="relative w-full {checked ? '[--muted-foreground:var(--foreground)]' : ''}">
      {@render content()}
    </span>
  {/snippet}
</RadioGroup.Card>
