<script lang="ts">
  import type { Snippet } from "svelte";
  import type {
    CoachGates,
    CoachLabels,
    CoachMarkAdapter,
    CoachRouter,
    SequenceConfig,
  } from "./types.js";
  import { createCoachMarkContext } from "./context.svelte.js";
  import { setCoachMarkContextRef } from "./coachmark.svelte.js";
  import { HistorySentinel } from "./history-sentinel.js";
  import Popover from "./popover/Popover.svelte";
  import { onMount } from "svelte";

  let {
    adapter,
    labels,
    sequences = {},
    gates = {},
    audience,
    settleDelay = 500,
    seenDwellMs = 2000,
    router,
    children,
  }: {
    adapter: CoachMarkAdapter;
    labels: CoachLabels;
    sequences?: SequenceConfig;
    gates?: CoachGates;
    /** The reader on this page, matched against each sequence's `audience`. */
    audience?: string;
    settleDelay?: number;
    seenDwellMs?: number;
    /** Without one, the back button leaves the page instead of dismissing an overlay. */
    router?: CoachRouter;
    children: Snippet;
  } = $props();

  // svelte-ignore state_referenced_locally
  const ctx = createCoachMarkContext(
    adapter,
    labels,
    sequences,
    settleDelay,
    seenDwellMs,
    () => gates,
    () => audience
  );
  setCoachMarkContextRef(ctx);

  $effect.pre(() => {
    ctx.labels = labels;
  });

  // The back button dismisses quietly, so no follow-on sequence appears.
  const sentinel = new HistorySentinel(() => {
    const key = ctx.activeKey;
    if (key) ctx.dismiss(key, { quiet: true });
  });

  // svelte-ignore state_referenced_locally
  if (router) sentinel.bindRouter(router);

  onMount(() => {
    const disconnect = sentinel.connect();
    ctx.initialize();
    return disconnect;
  });
</script>

{@render children()}
<Popover {sentinel} />
