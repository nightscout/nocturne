<script lang="ts">
  import { Button } from "@nocturne/ui/ui/button";
  import GuideHeading from "./GuideHeading.svelte";
  import type { Chapter } from "./plan.js";
  import { guide } from "./guide.svelte.js";
  import { product } from "./products.js";
  import SiteAddress from "./SiteAddress.svelte";
  import SiteButton from "./SiteButton.svelte";

  interface Props {
    /** The part that moves a sender to Nocturne. */
    chapter: Chapter;
    /** Everyone moved, so the part can continue. */
    onmoved: () => void;
    onleave: () => void;
  }

  let { chapter, onmoved, onleave }: Props = $props();

  const sender = $derived(
    chapter.steps.find((step) => step.product && step.product !== "nightscout")?.product
  );
  const name = $derived(sender ? product(sender).name : "Nightscout");
</script>

<GuideHeading>Move the other people first</GuideHeading>
<div class="mt-4 max-w-prose space-y-2 text-muted-foreground">
  <p>Nothing changed yet. The number in Nightscout is as up to date as before.</p>
  <p>
    Invite each person to Nocturne, and make sure that they see glucose there. In a clock or an app,
    enter {guide.stepReader.site ?? "the address of your Nocturne site"}.
  </p>
</div>
<SiteAddress help />
<div class="mt-6">
  <SiteButton label="Invite them to Nocturne" path="/settings/members" field={false} />
</div>
<div class="mt-6 flex flex-wrap items-center gap-x-6 gap-y-2">
  <Button size="cta" variant="outline" onclick={onleave}>Leave {name} as it is for now</Button>
  <Button variant="subtle" size="inline" class="min-h-11" onclick={onmoved}>
    Everyone has moved
  </Button>
</div>
