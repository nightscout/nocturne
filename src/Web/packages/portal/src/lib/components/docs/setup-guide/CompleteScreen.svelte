<script lang="ts">
  import { untrack } from "svelte";
  import { Button } from "@nocturne/ui/ui/button";
  import DocsHero from "#lib/components/docs/DocsHero.svelte";
  import { guide } from "./guide.svelte.js";
  import GuideHeading from "./GuideHeading.svelte";
  import { open } from "./open.js";
  import { isExtra } from "./progress.js";
  import { voice } from "./questions.svelte.js";
  import SetupPicture from "./SetupPicture.svelte";

  // Read one time: the lines draw themselves when the last part finished now, and not later.
  const lit = untrack(() => (guide.lit.length > 0 ? [...guide.connections.connected] : []));
  guide.lit = [];

  const asker = $derived(guide.reading.asker);
  const nightscoutRuns = $derived(
    guide.plan.chapters.some((chapter) => isExtra(chapter) && !guide.finished(chapter))
  );
</script>

<div class="grid grid-cols-1 items-start gap-10 py-4 lg:grid-cols-2 lg:gap-20 lg:py-10">
  <div class="min-w-0">
    <GuideHeading size="lead">Your setup is complete</GuideHeading>
    <div class="mt-4 max-w-prose space-y-2 text-lead text-muted-foreground">
      <p>Nothing else is necessary. This page can stay closed now.</p>
      {#if nightscoutRuns}
        <p>Nightscout can stay on. Turning it off is optional.</p>
      {/if}
      <p>Keep the alarms of the sensor and the pump on. Nocturne does not replace them.</p>
    </div>
    <div class="mt-8">
      <Button size="cta" variant="outline" onclick={() => open({ kind: "map" })}>
        Look at my plan
      </Button>
    </div>
  </div>
  <section
    aria-labelledby="finished-setup"
    class="min-w-0 overflow-hidden rounded-xl border border-border bg-background"
  >
    <!-- The painting is empty below the water, so its frame ends there. -->
    <div class="aspect-5/2 overflow-hidden">
      <DocsHero hero={{ artwork: "distant-mountains", palette: "moonlight" }} class="w-full" />
    </div>
    <h2 id="finished-setup" class="px-6 pt-4 text-xl font-semibold wrap-anywhere">
      {voice(asker, "Your Nocturne", `${asker.name}'s Nocturne`, "Their Nocturne")}
    </h2>
    <div class="px-6 pb-8 pt-4 sm:[zoom:1.15]"><SetupPicture status {lit} sequence /></div>
  </section>
</div>
