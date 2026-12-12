<!--
  The authenticated shell's self-opening surfaces on a new site's dashboard, wired as the layout
  wires them: the takeover queue, the first-run quick tour with the app's real sequences, gate and
  labels, the year in review announcement, and the import notice. `marksDelayMs` holds back the
  stored coach marks, as a slow API does while an import from Nightscout fills the database.
-->
<script lang="ts">
  import {
    CoachMarkProvider,
    coachmark,
    type CoachMarkAdapter,
    type MarkState,
  } from "@nocturne/coach";
  import "@nocturne/coach/theme.css";
  import { ONBOARDING_CORE_GATE, sequences } from "#lib/coach-marks/sequences.js";
  import { coachFor, coachLabels } from "#lib/coach-marks/copy.svelte.js";
  import CoachTakeover from "#lib/coach-marks/CoachTakeover.svelte";
  import ImportInBackgroundNotice from "#lib/components/migration/ImportInBackgroundNotice.svelte";
  import type { ImportWatcher } from "#lib/migration/background-import.svelte.js";
  import { createTakeoverQueue } from "#lib/takeovers/takeover-queue.svelte.js";
  import WrappedAnnouncement from "./WrappedAnnouncement.svelte";

  let {
    marksDelayMs = 0,
    importWatcher,
  }: { marksDelayMs?: number; importWatcher?: ImportWatcher } = $props();

  const adapter: CoachMarkAdapter = {
    fetchAll: () => new Promise<MarkState[]>((done) => setTimeout(() => done([]), marksDelayMs)),
    update: async () => {},
  };

  const takeovers = createTakeoverQueue({ onboardingComplete: () => true });
</script>

<CoachMarkProvider
  {adapter}
  labels={coachLabels()}
  {sequences}
  audience="member"
  gates={{ [ONBOARDING_CORE_GATE]: true }}
>
  <CoachTakeover />
  {#if importWatcher}
    <ImportInBackgroundNotice watcher={importWatcher} />
  {/if}
  <WrappedAnnouncement allowed importing={importWatcher?.following ?? false} />
  <output data-testid="to-see">{takeovers.waiting.map((offer) => offer.title).join(", ")}</output>
  <main id="main-content" tabindex="-1">
    <div {@attach coachmark(coachFor("quick-tour.current-bg"))}>Current glucose</div>
    <div {@attach coachmark(coachFor("quick-tour.widgets"))}>Widgets</div>
    <div {@attach coachmark(coachFor("quick-tour.chart"))}>Chart</div>
  </main>
</CoachMarkProvider>
