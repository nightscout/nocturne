<script lang="ts">
  import Check from "@lucide/svelte/icons/check";
  import ChevronRight from "@lucide/svelte/icons/chevron-right";
  import CirclePause from "@lucide/svelte/icons/circle-pause";
  import Printer from "@lucide/svelte/icons/printer";
  import { untrack } from "svelte";
  import { prefersReducedMotion } from "svelte/motion";
  import { MediaQuery } from "svelte/reactivity";
  import { fly } from "svelte/transition";
  import { Button } from "@nocturne/ui/ui/button";
  import { Item } from "@nocturne/ui/ui/item";
  import { guide } from "./guide.svelte.js";
  import GuideHeading from "./GuideHeading.svelte";
  import { deviceLabel } from "./plan.svelte.js";
  import { question } from "./questions.svelte.js";
  import { open } from "./screens.js";
  import SetupPicture from "./SetupPicture.svelte";
  import type { Chapter } from "./types.js";

  const plan = $derived(guide.plan);
  const next = $derived(guide.next);
  const nextStep = $derived(next && guide.nextStep(next));
  const done = $derived(plan.chapters.filter((chapter) => guide.finished(chapter)));
  const waiting = $derived(
    plan.chapters.filter((chapter) => chapter !== next && !guide.finished(chapter))
  );
  const lastNeeded = $derived(plan.chapters.findIndex((chapter) => chapter.glucose));
  /** The parts before the first glucose. All the others can wait. */
  const needed = $derived(
    waiting.filter((chapter) => plan.chapters.indexOf(chapter) <= lastNeeded)
  );
  const rest = $derived(waiting.filter((chapter) => !needed.includes(chapter)));
  const openQuestions = $derived(guide.questions.filter((id) => guide.open.includes(id)));

  // Read one time: the plan comes together after the last question, and is still after that.
  const assembling = guide.assembling && !prefersReducedMotion.current;
  guide.assembling = false;
  /** Only the position moves, so the text is readable from the first frame. */
  const settle = (order: number) => ({
    y: assembling ? 12 : 0,
    opacity: 1,
    delay: assembling ? order * 50 : 0,
    duration: assembling ? 300 : 0,
  });
  // A phone shows only the parts that come first.
  const wide = new MediaQuery("min-width: 64rem");
  const restOpen = untrack(() => wide.current || guide.glucoseShows);

  const go = (chapter: Chapter) => {
    guide.takeUp(chapter);
    open({ kind: "step", id: guide.nextStep(chapter).id, stuck: false });
  };

  function answerText(id: (typeof guide.questions)[number]): string {
    const titles = question(id, guide)
      .options.filter((option) => guide.has(id, option.id))
      .map((option) => option.title);
    return titles.join(", ") || "No answer";
  }
</script>

{#snippet row(chapter: Chapter, order: number)}
  {@const finished = guide.finished(chapter)}
  {@const later = guide.aside.includes(chapter.id)}
  {@const count = chapter.steps.filter((step) => guide.done.includes(step.id)).length}
  <li class="border-b border-border" in:fly|global={settle(order)}>
    <Item variant="row" size="lg" onclick={() => go(chapter)}>
      <span class="min-w-0 flex-1">
        <span class="block font-medium text-foreground">{chapter.title}</span>
        <span class="mt-0.5 block text-sm text-muted-foreground">
          {#if finished}
            {chapter.result}
          {:else if later}
            You left this part for later.
          {:else if count > 0}
            {count} of {chapter.steps.length} steps done
          {:else}
            {#if chapter.optional}Optional.{/if}
            {chapter.minutes[0]} to {chapter.minutes[1]} minutes
          {/if}
        </span>
        {#if chapter.warning && !finished}
          <span class="mt-1 block text-sm text-foreground">{chapter.warning}</span>
        {/if}
      </span>
      {#if finished}
        <span class="flex items-center gap-1 text-sm text-muted-foreground">
          <Check class="size-4 text-brand" aria-hidden="true" />
          Done
        </span>
      {:else if later}
        <span class="flex items-center gap-1 text-sm text-muted-foreground">
          <CirclePause class="size-4" aria-hidden="true" />
          Waiting
        </span>
      {:else}
        <ChevronRight class="size-4 text-muted-foreground" aria-hidden="true" />
      {/if}
    </Item>
  </li>
{/snippet}

{#snippet legend()}
  <p class="mt-6 text-xs text-muted-foreground">
    A dashed line is planned. A solid line is connected. “Ready” is prepared, but no reading arrived
    yet.
  </p>
{/snippet}

<div class="grid grid-cols-1 gap-12 py-4 lg:grid-cols-[minmax(0,1fr)_20rem] lg:gap-20 lg:py-10">
  <div class="min-w-0">
    <GuideHeading>
      {#if guide.complete}
        Your setup is complete
      {:else if guide.self}
        Your plan
      {:else if guide.name}
        The plan for {guide.name}
      {:else}
        Their plan
      {/if}
    </GuideHeading>

    {#if next && nextStep}
      <section
        class="mt-6 rounded-xl border border-border bg-card p-6"
        aria-labelledby="map-next"
        in:fly|global={settle(0)}
      >
        <p class="text-sm text-muted-foreground">Next</p>
        <h2 id="map-next" class="mt-1 text-xl font-semibold">{next.title}</h2>
        <p class="mt-1 text-muted-foreground">At the end: {next.result}</p>
        {#if next.warning}<p class="mt-2">{next.warning}</p>{/if}
        <h3 class="mt-5 text-sm font-medium">What you need</h3>
        <ul class="mt-1 list-disc space-y-1 pl-5 text-sm text-muted-foreground">
          {#each next.needs as need (need)}
            <li>{need}</li>
          {/each}
        </ul>
        <div class="mt-6 flex flex-wrap items-center gap-x-4 gap-y-2">
          <Button size="cta" onclick={() => go(next)}>
            {next.steps.some((step) => guide.done.includes(step.id))
              ? "Continue"
              : "Start this part"}
          </Button>
          <span class="text-sm text-muted-foreground">{deviceLabel(nextStep.device, guide)}</span>
        </div>
      </section>
    {:else if !guide.complete}
      <p class="mt-4 max-w-prose text-lead text-muted-foreground">
        You left the other parts for later. Everything that you finished continues to work.
      </p>
    {:else}
      <p class="mt-4 max-w-prose text-lead text-muted-foreground">
        All the parts are connected. Keep the alarms of the sensor and the pump on. Nocturne does
        not replace them.
      </p>
    {/if}

    <details class="mt-8 lg:hidden">
      <summary class="w-fit cursor-pointer rounded-sm py-2 font-medium">
        <h2 class="inline">See the picture of the setup</h2>
      </summary>
      <div class="mt-4"><SetupPicture status /></div>
      {@render legend()}
    </details>

    {#if needed.length > 0}
      <section class="mt-10" aria-labelledby="map-needed">
        <h2 id="map-needed" class="text-lg font-semibold">After that, until glucose shows</h2>
        <ol class="mt-3 list-none border-t border-border p-0">
          {#each needed as chapter, index (chapter.id)}
            {@render row(chapter, index + 1)}
          {/each}
        </ol>
      </section>
    {/if}

    {#if rest.length > 0}
      <p class="mt-6 max-w-prose text-lead" in:fly|global={settle(needed.length + 1)}>
        {#if guide.glucoseShows}
          Glucose shows in Nocturne. You can stop here for as long as you want.
        {:else}
          Glucose then shows in Nocturne, and you can stop there. The other parts can wait.
        {/if}
      </p>
      <details class="mt-8" open={restOpen}>
        <summary class="w-fit cursor-pointer rounded-sm py-2 text-lg font-semibold">
          <h2 class="inline">Later, if you want ({rest.length})</h2>
        </summary>
        <ol class="mt-3 list-none border-t border-border p-0">
          {#each rest as chapter, index (chapter.id)}
            {@render row(chapter, Math.min(needed.length + 2 + index, 6))}
          {/each}
        </ol>
      </details>
    {/if}

    {#if done.length > 0}
      <details class="mt-8" open={!next}>
        <summary class="w-fit cursor-pointer rounded-sm py-2 text-lg font-semibold">
          <h2 class="inline">Done ({done.length})</h2>
        </summary>
        <ol class="mt-3 list-none border-t border-border p-0">
          {#each done as chapter (chapter.id)}
            {@render row(chapter, 0)}
          {/each}
        </ol>
      </details>
    {/if}
    <p class="mt-4 text-sm text-muted-foreground">
      The times are samples for this prototype. Nobody measured them yet.
    </p>

    {#if plan.covered.length > 0}
      <section class="mt-10" aria-labelledby="map-covered">
        <h2 id="map-covered" class="text-lg font-semibold">Already covered</h2>
        <dl class="mt-3 space-y-3">
          {#each plan.covered as item (item.title)}
            <div>
              <dt class="font-medium">{item.title}</dt>
              <dd class="text-sm text-muted-foreground">{item.reason}</dd>
            </div>
          {/each}
        </dl>
      </section>
    {/if}

    {#if plan.notYet.length > 0}
      <section class="mt-10" aria-labelledby="map-not-yet">
        <h2 id="map-not-yet" class="text-lg font-semibold">Not possible yet</h2>
        <dl class="mt-3 space-y-3">
          {#each plan.notYet as item (item.title)}
            <div>
              <dt class="font-medium">{item.title}</dt>
              <dd class="text-sm text-muted-foreground">{item.reason}</dd>
            </div>
          {/each}
        </dl>
      </section>
    {/if}

    {#if openQuestions.length > 0}
      <section class="mt-10" aria-labelledby="map-open">
        <h2 id="map-open" class="text-lg font-semibold">Questions you left open</h2>
        <p class="mt-1 text-sm text-muted-foreground">
          The plan works without them. An answer makes it more exact.
        </p>
        <ul class="mt-2 list-none p-0">
          {#each openQuestions as id (id)}
            <li>
              <Button
                variant="link-underlined"
                size="inline"
                class="min-h-11"
                onclick={() => open({ kind: "question", id })}
              >
                {question(id, guide).title}
              </Button>
            </li>
          {/each}
        </ul>
      </section>
    {/if}

    <details class="mt-10">
      <summary class="w-fit cursor-pointer rounded-sm py-2 font-medium">
        <h2 class="inline">Change an answer</h2>
      </summary>
      <ul class="mt-3 list-none border-t border-border p-0">
        {#each guide.questions as id (id)}
          <li class="border-b border-border">
            <Item variant="row" size="lg" onclick={() => open({ kind: "question", id })}>
              <span class="min-w-0 flex-1">
                <span class="block text-sm text-muted-foreground">{question(id, guide).title}</span>
                <span class="block">{answerText(id)}</span>
              </span>
              <span class="text-sm underline underline-offset-4">Change</span>
            </Item>
          </li>
        {/each}
      </ul>
    </details>

    <div class="mt-10 flex flex-wrap items-center gap-x-6 gap-y-4 border-t border-border pt-6">
      <Button variant="outline" onclick={() => open({ kind: "print" })}>
        <Printer aria-hidden="true" />
        One page to print
      </Button>
    </div>
  </div>

  <aside class="hidden lg:block" aria-label="Your setup">
    <div class="sticky top-28">
      <SetupPicture status />
      {@render legend()}
    </div>
  </aside>
</div>
