<!--
  A compact mark in a roster row that keeps its detail out of the row: a tooltip on hover and keyboard focus, and the
  same detail in a popover on a click, a tap or Enter, which is how a touch reader reaches it. The button is outside
  the person's link and positioned, so it takes its own click (PersonSelect). `description` is the detail as text: it
  describes the button while both surfaces are closed.
-->
<script lang="ts">
  import type { Snippet } from "svelte";
  import { mergeProps } from "bits-ui";
  import * as Popover from "#lib/components/ui/popover/index.js";
  import * as Tooltip from "#lib/components/ui/tooltip/index.js";

  interface Props {
    /** The button's accessible name. */
    label: string;
    description: string;
    class?: string;
    testid?: string;
    trigger: Snippet;
    detail: Snippet;
  }

  const { label, description, class: className = "", testid, trigger, detail }: Props = $props();

  const descriptionId = $props.id();
  let open = $state(false);
  let hinted = $state(false);
</script>

<Popover.Root bind:open>
  <!-- The popover replaces the tooltip: a key press that opens it leaves the pointer and the focus where they were. -->
  <Tooltip.Root bind:open={() => hinted && !open, (value) => (hinted = value)}>
    <Tooltip.Trigger>
      {#snippet child({ props: tooltipProps })}
        <Popover.Trigger>
          {#snippet child({ props: popoverProps })}
            <button
              {...mergeProps(tooltipProps, popoverProps, {
                onclick: (event: MouseEvent) => event.stopPropagation(),
              })}
              type="button"
              aria-label={label}
              aria-describedby={descriptionId}
              data-testid={testid}
              class="relative -my-0.5 inline-flex h-6 min-w-6 shrink-0 items-center justify-center gap-0.5 rounded-sm px-1 text-xs font-medium tabular-nums outline-none hover:bg-accent focus-visible:ring-3 focus-visible:ring-ring/50 aria-expanded:bg-accent {className}"
            >
              {@render trigger()}
            </button>
          {/snippet}
        </Popover.Trigger>
      {/snippet}
    </Tooltip.Trigger>
    <Tooltip.Content variant="popover" class="max-w-80 text-xs" data-testid="row-disclosure-tooltip">
      {@render detail()}
    </Tooltip.Content>
  </Tooltip.Root>
  <Popover.Content
    aria-label={label}
    align="start"
    class="w-auto max-w-80 p-3 text-xs"
    data-testid="row-disclosure-popover"
  >
    {@render detail()}
  </Popover.Content>
</Popover.Root>
<span id={descriptionId} hidden>{description}</span>
