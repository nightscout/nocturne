<script lang="ts">
  import { Button } from "@nocturne/ui/ui/button";
  import DocsHero from "#lib/components/docs/DocsHero.svelte";
  import GuideHeading from "./GuideHeading.svelte";
  import SetupPicture from "./SetupPicture.svelte";
  import { placeText, stepText } from "./steps.svelte.js";
  import { endingOf } from "./ending.svelte.js";
  import { guide } from "./guide.svelte.js";
  import { open } from "./open.js";
  import { misfitText } from "./phone-notes.js";

  const ending = $derived(endingOf(guide));
  const misfit = $derived(guide.blockers[0]);
  const question = $derived(guide.mapped ? (misfit?.question ?? null) : guide.firstUnanswered());
  const turnOffFirst = $derived(guide.stillOn.some(({ glucose }) => glucose === undefined));
  const next = $derived(guide.mapped && !misfit && !turnOffFirst ? guide.next : undefined);
  // A part that asks something opens on the map, which has the question.
  const step = $derived(next && next.asks.length === 0 ? guide.nextStep(next) : undefined);
  const text = $derived(next && step && stepText(step, next.id, guide.stepReader));

  function proceed() {
    if (question) open({ kind: "question", id: question });
    else if (step) open({ kind: "step", id: step.id, stuck: false });
    else {
      guide.reachMap();
      open({ kind: "map" });
    }
  }
</script>

<div
  class="grid grid-cols-1 items-center gap-12 py-8 lg:grid-cols-[minmax(0,1fr)_20rem] lg:gap-20 lg:py-16"
>
  <div>
    <DocsHero hero={{ artwork: "crescent-moon", palette: "moonlight" }} class="mb-6 w-28 sm:w-36" />
    <GuideHeading size="lead">Welcome back</GuideHeading>
    <p class="mt-4 max-w-prose text-lead text-muted-foreground">
      {#if misfit}
        {misfitText(guide.blockers, guide.reading.asker.helps)} The guide asks you to select again.
        {#if guide.done.length > 0}Your finished steps stay.{/if}
      {:else if question}
        Your answers are still here. You can continue with the next question.
      {:else if !guide.mapped}
        Your answers are still here, and your plan is ready.
      {:else if turnOffFirst}
        Your plan is still here. It starts with something to turn off in Nocturne.
      {:else if !next && !guide.complete}
        Your plan is still here, with the parts that you left for later.
      {:else if !next}
        {ending.title}. The plan is still here if you want to look at it.
      {:else if guide.glucoseShows}
        Glucose already shows in Nocturne. You can do the rest at any time.
      {:else}
        Your place is still here. The next step is ready when you are.
      {/if}
    </p>
    {#if next && step && text}
      <div class="mt-8 max-w-prose border-l border-border pl-4">
        <p class="text-sm text-muted-foreground">Your next step</p>
        <p class="mt-1 text-lg font-medium">{text.title}</p>
        <p class="mt-1 text-sm text-muted-foreground">
          {placeText(step, next.id, guide.stepReader)}
        </p>
      </div>
    {/if}
    <div class="mt-8 flex flex-wrap gap-3">
      <Button size="cta" onclick={proceed}>{step || question ? "Continue" : "Open my plan"}</Button>
      {#if step}
        <Button size="cta" variant="ghost" onclick={() => open({ kind: "map" })}>
          See the whole plan
        </Button>
      {/if}
    </div>
  </div>
  <div class="hidden lg:block"><SetupPicture status /></div>
</div>
