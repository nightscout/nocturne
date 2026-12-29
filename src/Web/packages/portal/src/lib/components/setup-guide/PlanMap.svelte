<script lang="ts">
  import Check from "@lucide/svelte/icons/check";
  import ChevronRight from "@lucide/svelte/icons/chevron-right";
  import Printer from "@lucide/svelte/icons/printer";
  import { Button } from "@nocturne/ui/ui/button";
  import { Item } from "@nocturne/ui/ui/item";
  import ClearPlan from "./ClearPlan.svelte";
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
  const main = $derived(plan.chapters.filter((chapter) => !chapter.optional));
  const later = $derived(plan.chapters.filter((chapter) => chapter.optional));
  const openQuestions = $derived(guide.questions.filter((id) => guide.open.includes(id)));

  const go = (chapter: Chapter) =>
    open({ kind: "step", id: guide.nextStep(chapter).id, stuck: false });

  function answerText(id: (typeof guide.questions)[number]): string {
    const titles = question(id, guide)
      .options.filter((option) => guide.has(id, option.id))
      .map((option) => option.title);
    return titles.join(", ") || "No answer";
  }
</script>

{#snippet row(chapter: Chapter)}
  {@const finished = guide.finished(chapter)}
  {@const count = chapter.steps.filter((step) => guide.done.includes(step.id)).length}
  <li class="border-b border-border">
    <Item variant="row" size="lg" onclick={() => go(chapter)}>
      <span class="min-w-0 flex-1">
        <span class="block font-medium text-foreground">{chapter.title}</span>
        <span class="mt-0.5 block text-sm text-muted-foreground">
          {#if finished}
            {chapter.result}
          {:else if count > 0}
            {count} of {chapter.steps.length} steps done
          {:else}
            {chapter.minutes[0]} to {chapter.minutes[1]} minutes (sample time)
          {/if}
        </span>
      </span>
      {#if finished}
        <span class="flex items-center gap-1 text-sm text-muted-foreground">
          <Check class="size-4 text-brand" aria-hidden="true" />
          Done
        </span>
      {:else}
        <ChevronRight class="size-4 text-muted-foreground" aria-hidden="true" />
      {/if}
    </Item>
  </li>
{/snippet}

<div class="grid gap-12 py-4 lg:grid-cols-[minmax(0,1fr)_20rem] lg:gap-20 lg:py-10">
  <div class="min-w-0">
    <GuideHeading>
      {#if !next}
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
      <section class="mt-6 rounded-xl border border-border bg-card p-6" aria-labelledby="map-next">
        <p class="text-sm text-muted-foreground">Next</p>
        <h2 id="map-next" class="mt-1 text-xl font-semibold">{next.title}</h2>
        <p class="mt-1 text-muted-foreground">
          {next.result}
        </p>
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
    {:else}
      <p class="mt-4 max-w-prose text-lead text-muted-foreground">
        All the parts are connected. Keep the alarms of your sensor and pump on. Nocturne does not
        replace them.
      </p>
    {/if}

    <section class="mt-10" aria-labelledby="map-parts">
      <h2 id="map-parts" class="text-lg font-semibold">All the parts, in order</h2>
      <ol class="mt-3 list-none border-t border-border p-0">
        {#each main as chapter (chapter.id)}
          {@render row(chapter)}
          {#if chapter.glucose}
            <li class="border-b border-border px-4 py-4 text-sm text-muted-foreground">
              {#if guide.finished(chapter)}
                Glucose shows in Nocturne. You can stop here for as long as you want.
              {:else}
                From here, glucose shows in Nocturne. You can stop here, or do the rest on another
                day.
              {/if}
            </li>
          {/if}
        {/each}
      </ol>
      {#if later.length > 0}
        <h3 class="mt-8 text-sm font-medium">Optional, on any later day</h3>
        <ol class="mt-3 list-none border-t border-border p-0">
          {#each later as chapter (chapter.id)}
            {@render row(chapter)}
          {/each}
        </ol>
      {/if}
    </section>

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
      <summary class="w-fit cursor-pointer rounded-sm font-medium">Change an answer</summary>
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
      <ClearPlan />
    </div>
  </div>

  <aside class="lg:row-auto" aria-label="Your setup">
    <div class="lg:sticky lg:top-28">
      <SetupPicture status />
      <p class="mt-6 text-xs text-muted-foreground">
        A dashed line is planned. A solid line is connected.
      </p>
    </div>
  </aside>
</div>
