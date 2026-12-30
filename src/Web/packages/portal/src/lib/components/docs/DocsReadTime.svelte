<script lang="ts">
  import { onMount } from "svelte";
  import { afterNavigate } from "$app/navigation";
  import { READ_MILESTONES, track } from "#lib/analytics.js";
  import { TICK_MS, watchEngaged, type EngagedTimer } from "./engaged.js";

  let engagedMs = 0;
  let next = 0;
  let timer: EngagedTimer | undefined;

  function tick() {
    engagedMs += TICK_MS;
    while (next < READ_MILESTONES.length && engagedMs >= Number(READ_MILESTONES[next]) * 1000) {
      track("Docs Read", { seconds: READ_MILESTONES[next] });
      next++;
    }
  }

  onMount(() => {
    timer = watchEngaged(tick);
    return () => timer?.stop();
  });

  // Each pageview starts its own count; arriving on the page is activity.
  afterNavigate(() => {
    engagedMs = 0;
    next = 0;
    timer?.active();
  });
</script>
