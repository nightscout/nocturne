<script lang="ts">
  import type { Snippet } from "svelte";
  import { coachmark } from "@nocturne/coach";
  import { coachFor } from "#lib/coach-marks/copy.svelte.js";

  const { children }: { children: Snippet } = $props();
</script>

<div {@attach coachmark(coachFor("share-tour.reading"))}>{@render children()}</div>
