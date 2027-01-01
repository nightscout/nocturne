<script lang="ts" generics="T extends string">
  import { onMount, type Snippet } from "svelte";
  import { RadioGroup } from "@nocturne/ui/ui/radio-group";
  import ChoiceCard from "@nocturne/app/components/wizard/ChoiceCard.svelte";
  import { cn } from "@nocturne/ui/utils";
  import type { DocsChoice } from "./choice.svelte.js";

  interface Option {
    value: T;
    title: string;
    description?: string;
  }

  interface Props {
    choice: DocsChoice<T>;
    label: string;
    options: readonly Option[];
    /** In place of the cards before the page runs in a browser: the prerender, or no JavaScript. */
    resting: Snippet<[labelId: string]>;
    /** Shows `resting` in the browser too. */
    rests?: boolean;
    /** What the choice does, below the cards. */
    hint: Snippet;
    class?: string;
  }

  let { choice, label, options, resting, rests = false, hint, class: className }: Props = $props();

  const labelId = $props.id();

  onMount(() => choice.start());
</script>

<div class="not-prose mb-8">
  <p id={labelId} class="text-sm font-medium text-foreground mb-3">{label}</p>
  {#if rests || !choice.started}
    {@render resting(labelId)}
  {:else}
    <RadioGroup
      value={choice.current ?? ""}
      onValueChange={(value) => choice.choose(value)}
      aria-labelledby={labelId}
      class={cn("sm:grid-cols-2", className)}
    >
      {#each options as { value, title, description } (value)}
        <ChoiceCard {value}>
          <span class="flex flex-col gap-2 pr-7">
            <span class="text-sm font-semibold text-foreground">{title}</span>
            {#if description}
              <span class="text-sm text-muted-foreground">{description}</span>
            {/if}
          </span>
        </ChoiceCard>
      {/each}
    </RadioGroup>
    <p class="text-sm text-muted-foreground mt-3 mb-0" aria-live="polite">{@render hint()}</p>
  {/if}
</div>
