<script lang="ts">
  import { Button } from "@nocturne/ui/ui/button";
  import DocsHero from "#lib/components/docs/DocsHero.svelte";
  import { guide } from "./guide.svelte.js";
  import GuideHeading from "./GuideHeading.svelte";
  import { open } from "./open.js";
  import SetupPicture from "./SetupPicture.svelte";

  const question = $derived(guide.mapped ? null : guide.firstUnanswered());

  function proceed() {
    if (question) {
      open({ kind: "question", id: question });
      return;
    }
    guide.reachMap();
    open({ kind: "map" });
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
      {:else}
        Your answers are still here, and your plan is ready.
      {/if}
    </p>
    <div class="mt-8">
      <Button size="cta" onclick={proceed}>{question ? "Continue" : "Open my plan"}</Button>
    </div>
  </div>
  <div class="hidden lg:block"><SetupPicture /></div>
</div>
