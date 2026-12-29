<script lang="ts">
  import { Button } from "@nocturne/ui/ui/button";
  import { guide } from "./guide.svelte.js";
  import GuideHeading from "./GuideHeading.svelte";
  import { open } from "./open.js";
  import type { PlanCopy } from "./plan-copy.js";

  interface Props {
    copy: PlanCopy;
  }

  let { copy }: Props = $props();

  const steps = $derived(copy.done.length);

  // The link leaves the address and the history with the answer.
  function use() {
    guide.adopt(copy);
    const question = guide.mapped ? null : guide.firstUnanswered();
    open(question ? { kind: "question", id: question } : { kind: "map" }, { replace: true });
  }

  function keep() {
    open({ kind: "front" }, { replace: true });
  }
</script>

<div class="mx-auto max-w-2xl py-8 lg:py-16">
  <GuideHeading>
    {guide.begun ? "Use the plan from the link?" : "Continue with the plan from the link"}
  </GuideHeading>
  <div class="mt-4 max-w-prose space-y-2 text-muted-foreground">
    <p>
      The link is a copy of a plan from the moment that somebody made it.
      {#if steps > 0}Its finished steps come too.{/if}
      Use it only if the plan is yours.
    </p>
    <p>
      The name and the address of the site are not in the link. You can enter them again on this
      device.
    </p>
    {#if guide.begun}
      <p class="text-foreground">
        This browser has a plan already. The plan from the link takes its place, and also deletes
        the name, the site address and the finished steps of the old plan.
      </p>
    {/if}
  </div>
  <div class="mt-8 flex flex-wrap gap-3">
    <!-- The main button never deletes a plan. -->
    {#if guide.begun}
      <Button size="cta" onclick={keep}>Keep my old plan</Button>
      <Button size="cta" variant="outline" onclick={use}>Use the plan from the link</Button>
    {:else}
      <Button size="cta" onclick={use}>Use the plan from the link</Button>
      <Button size="cta" variant="outline" onclick={keep}>Do not use it</Button>
    {/if}
  </div>
</div>
