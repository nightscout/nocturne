<script lang="ts">
  import ArrowRight from "@lucide/svelte/icons/arrow-right";
  import ChoiceCard from "@nocturne/app/components/wizard/ChoiceCard.svelte";
  import { Button } from "@nocturne/ui/ui/button";
  import { RadioGroup } from "@nocturne/ui/ui/radio-group";
  import { track } from "#lib/analytics.js";
  import NodeTile from "../setup-guide/NodeTile.svelte";
  import { INSTALL_PLACE_IDS, suggestedGuide } from "./guide-ids.js";
  import { installPlaces } from "./install-places.svelte.js";

  interface Props {
    /** The guides that the page lists. */
    guides: readonly { readonly id: string; readonly title: string; readonly href: string }[];
  }

  let { guides }: Props = $props();

  const LABEL = "Where will Nocturne run?";
  const places = installPlaces();
  let place = $state("");
  const known = $derived(INSTALL_PLACE_IDS.find((id) => id === place));
  const guide = $derived(known && guides.find(({ id }) => id === suggestedGuide(known)));
</script>

<div class="not-prose mb-4">
  <RadioGroup bind:value={place} aria-label={LABEL} class="sm:grid-cols-2">
    {#each places as { id, title, description, facts, ...look } (id)}
      <ChoiceCard value={id}>
        <span class="flex items-center gap-3 pr-7">
          <NodeTile node={look} />
          <span class="min-w-0">
            <span class="block text-sm font-semibold text-foreground">{title}</span>
            {#if description}
              <span class="mt-1 block text-sm text-muted-foreground">{description}</span>
            {/if}
            {#each facts as fact (fact)}
              <span class="mt-1 block text-sm text-muted-foreground">{fact}</span>
            {/each}
          </span>
        </span>
      </ChoiceCard>
    {/each}
  </RadioGroup>
</div>
<div class="not-prose mb-8" aria-live="polite">
  {#if guide}
    <Button
      size="cta"
      href={guide.href}
      onclick={() => track("Install Platform", { platform: guide.id })}
    >
      Open the {guide.title} guide
      <ArrowRight aria-hidden="true" />
    </Button>
  {/if}
</div>
