<!--
  A compact mark in a roster row that keeps its detail out of the row: a tooltip on hover and keyboard focus, and the
  same detail in a popover on a click, a tap or Enter, which is how a touch reader reaches it. The button is outside
  the person's link and positioned, so it takes its own click (PersonSelect). `description` is the detail as text: it
  describes the button while both surfaces are closed.
-->
<script lang="ts">
  import type { Snippet } from "svelte";
  import { mergeProps } from "bits-ui";
  import { Button } from "#lib/components/ui/button/index.js";
  import * as Popover from "#lib/components/ui/popover/index.js";
  import * as Tooltip from "#lib/components/ui/tooltip/index.js";

  interface Props {
    /** The button's accessible name. */
    label: string;
    description: string;
    testid?: string;
    trigger: Snippet;
    detail: Snippet;
  }

  const { label, description, testid, trigger, detail }: Props = $props();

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
            <!-- The negative margin keeps a row with a mark as tall as a row with none. -->
            <Button
              {...mergeProps(tooltipProps, popoverProps, {
                onclick: (event: MouseEvent) => event.stopPropagation(),
              })}
              variant="ghost-muted"
              size="xs"
              aria-label={label}
              aria-describedby={descriptionId}
              data-testid={testid}
              class="relative -my-1 shrink-0"
            >
              {@render trigger()}
              {#if open}
                <span
                  class="pointer-events-none absolute inset-0 rounded-md bg-foreground/10"
                  data-testid="row-disclosure-open"
                ></span>
              {/if}
            </Button>
          {/snippet}
        </Popover.Trigger>
      {/snippet}
    </Tooltip.Trigger>
    <Tooltip.Content variant="popover" class="max-w-80" data-testid="row-disclosure-tooltip">
      {@render detail()}
    </Tooltip.Content>
  </Tooltip.Root>
  <Popover.Content
    role="dialog"
    aria-label={label}
    align="start"
    class="w-auto max-w-80 p-3"
    data-testid="row-disclosure-popover"
  >
    <div class="text-sm">{@render detail()}</div>
  </Popover.Content>
</Popover.Root>
<span id={descriptionId} hidden>{description}</span>
