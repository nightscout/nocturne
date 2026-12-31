<script lang="ts">
  import { Button } from "@nocturne/ui/ui/button";
  import { guide } from "./guide.svelte.js";
  import GuideHeading from "./GuideHeading.svelte";
  import { open } from "./open.js";
</script>

<div class="mx-auto max-w-2xl py-8 lg:py-16">
  <GuideHeading>This link is not complete</GuideHeading>
  <div class="mt-4 max-w-prose space-y-2 text-muted-foreground">
    <p class="text-foreground">
      A part of the link is missing, so the guide does not use its plan. Make a new link on the
      other device.
    </p>
    <p>
      Open your plan there, and select “Continue on another device”. Copy the full link, or use the
      code.
    </p>
    {#if guide.begun}<p>The plan in this browser stays as it is.</p>{/if}
  </div>
  <div class="mt-8">
    <Button size="cta" onclick={() => open({ kind: "front" }, { replace: true })}>
      {guide.begun ? "Open my plan" : "Go to the start of the guide"}
    </Button>
  </div>
</div>
