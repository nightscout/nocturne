<script lang="ts">
  import { Button } from "@nocturne/ui/ui/button";
  import DocsHero from "#lib/components/docs/DocsHero.svelte";
  import GuideHeading from "./GuideHeading.svelte";
  import SetupPicture from "./SetupPicture.svelte";
  import { deviceLabel } from "./plan.svelte.js";
  import { guide } from "./guide.svelte.js";
  import { open } from "./screens.js";

  const question = $derived(guide.mapped ? null : guide.firstUnanswered());
  const step = $derived(guide.next && guide.nextStep(guide.next));

  function proceed() {
    if (question) open({ kind: "question", id: question });
    else if (step && guide.mapped) open({ kind: "step", id: step.id, stuck: false });
    else open({ kind: "map" });
  }
</script>

<div
  class="grid grid-cols-1 items-center gap-12 py-8 lg:grid-cols-[minmax(0,1fr)_20rem] lg:gap-20 lg:py-16"
>
  <div>
    <DocsHero hero={{ artwork: "crescent-moon", palette: "moonlight" }} class="mb-6 w-28 sm:w-36" />
    <GuideHeading size="lead">Welcome back</GuideHeading>
    <p class="mt-4 max-w-prose text-lead text-muted-foreground">
      {#if question}
        Your answers are still here. You can continue with the next question.
      {:else if !guide.mapped}
        Your answers are still here, and your plan is ready.
      {:else if !step && !guide.complete}
        Your plan is still here, with the parts that you left for later.
      {:else if !step}
        Your setup is complete. The plan is still here if you want to look at it.
      {:else if guide.glucoseShows}
        Glucose already shows in Nocturne. You can do the rest at any time.
      {:else}
        Your place is still here. The next step is ready when you are.
      {/if}
    </p>
    {#if step && guide.mapped}
      <div class="mt-8 max-w-prose border-l border-border pl-4">
        <p class="text-sm text-muted-foreground">Your next step</p>
        <p class="mt-1 text-lg font-medium">{step.title}</p>
        <p class="mt-1 text-sm text-muted-foreground">{deviceLabel(step.device, guide)}</p>
      </div>
    {/if}
    <div class="mt-8 flex flex-wrap gap-3">
      <Button size="cta" onclick={proceed}>{step || question ? "Continue" : "Open my plan"}</Button>
      {#if guide.mapped && step}
        <Button size="cta" variant="ghost" onclick={() => open({ kind: "map" })}>
          See the whole plan
        </Button>
      {/if}
    </div>
  </div>
  <div class="hidden lg:block"><SetupPicture status /></div>
</div>
