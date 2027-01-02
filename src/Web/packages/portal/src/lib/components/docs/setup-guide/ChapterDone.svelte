<script lang="ts">
  import { untrack } from "svelte";
  import { Button } from "@nocturne/ui/ui/button";
  import DocsHero from "#lib/components/docs/DocsHero.svelte";
  import { guide } from "./guide.svelte.js";
  import GuideHeading from "./GuideHeading.svelte";
  import { open } from "./open.js";
  import type { Chapter } from "./plan.js";
  import { CHAT_APPS } from "./products.js";
  import SetupPicture from "./SetupPicture.svelte";
  import {
    alarmSources,
    chapterLimits,
    chapterResult,
    placeText,
    stillOnText,
  } from "./steps.svelte.js";
  import { chapterTitle } from "./text.svelte.js";

  interface Props {
    chapter: Chapter;
  }

  let { chapter }: Props = $props();

  // Read one time: the lines draw themselves for a part that finished now, not for one from before.
  const lit = untrack(() => guide.lit);
  guide.lit = [];

  const isReading = $derived(chapter.id === "first-reading");
  const next = $derived(guide.next);
  const step = $derived(next && guide.nextStep(next));
  /** A card of the plan that comes before the next part. */
  const [card] = $derived(guide.cards.now);
  const isAlerts = $derived(chapter.id === "alerts" || chapter.id === "more-alerts");
  const canAddChat = $derived(
    isAlerts &&
      guide.reading.asker.chats.length > 0 &&
      guide.reading.asker.chats.length < CHAT_APPS.length
  );
  const device = $derived(next && step && placeText(step, next.id, guide.stepReader));
</script>

<div class="grid grid-cols-1 gap-12 py-4 lg:grid-cols-[minmax(0,1fr)_20rem] lg:gap-20 lg:py-10">
  <div class="min-w-0">
    {#if isReading}
      <DocsHero
        hero={{ artwork: "hub-dawn-ridges", palette: "dusk" }}
        class="mb-6 w-full max-w-56 sm:max-w-72"
      />
    {/if}
    <GuideHeading>{chapterResult(chapter, guide.stepReader)}</GuideHeading>
    <div class="mt-4 max-w-prose space-y-2 text-lead text-muted-foreground">
      {#if isReading}
        {#each chapterLimits(chapter) as limit (limit)}<p>{limit}</p>{/each}
        {#if guide.stepReader.lacksReadings}
          <p>This part is done.</p>
        {:else}
          <p>
            The most important part is done. You can stop here, today or for good.
            {#if next}The other parts add to it.{/if}
          </p>
        {/if}
        <p>
          Keep the alarms of {alarmSources(guide.stepReader)} on. Nocturne does not replace them.
        </p>
      {:else if next}
        <p>This part is done. To stop for now, close this page. This browser keeps your place.</p>
      {:else if guide.complete || guide.blockers.length > 0}
        <p>This part is done.</p>
      {:else}
        <p>This part is done. The parts that you left for later stay in your plan.</p>
      {/if}
    </div>

    {#if card}
      <div class="mt-8" data-card-first>
        <p class="text-sm text-muted-foreground">Before the next part, do this in your plan</p>
        <p class="mt-1 text-lg font-medium">{stillOnText(card, guide.stepReader).title}</p>
      </div>
    {:else if next}
      <div class="mt-8">
        <p class="text-sm text-muted-foreground">The next part can wait until you are ready</p>
        <p class="mt-1 text-lg font-medium">{chapterTitle(next.id, guide.moves)}</p>
        {#if device}<p class="mt-1 text-sm text-muted-foreground">{device}</p>{/if}
      </div>
    {/if}
    <div class="mt-6 flex flex-wrap gap-3">
      {#if step && !card && next?.asks.length === 0}
        <Button size="cta" onclick={() => open({ kind: "step", id: step.id, stuck: false })}>
          Continue
        </Button>
        <Button size="cta" variant="ghost-muted" onclick={() => open({ kind: "map" })}>
          My plan
        </Button>
      {:else}
        <Button
          size="cta"
          onclick={() => open(guide.complete ? { kind: "complete" } : { kind: "map" })}
        >
          {guide.complete ? "Continue" : "Open my plan"}
        </Button>
      {/if}
    </div>
    {#if canAddChat}
      <Button
        variant="subtle"
        size="inline"
        class="mt-3 min-h-11"
        onclick={() => open({ kind: "question", id: "chat" })}
      >
        Add another chat app
      </Button>
    {/if}
  </div>
  <div><SetupPicture status {lit} /></div>
</div>
