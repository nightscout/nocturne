<script lang="ts">
  import { afterNavigate } from "$app/navigation";
  import { page } from "$app/state";
  import { flushSync, onMount } from "svelte";
  import { SETUP_GUIDE_LISTED } from "#lib/data/setup-guide-launch.js";
  import ChapterDone from "./ChapterDone.svelte";
  import ClearPlan from "./ClearPlan.svelte";
  import CountNote from "./CountNote.svelte";
  import CompleteScreen from "./CompleteScreen.svelte";
  import CopyScreen from "./CopyScreen.svelte";
  import CutLinkScreen from "./CutLinkScreen.svelte";
  import DeviceScreen from "./DeviceScreen.svelte";
  import FrontPage from "./FrontPage.svelte";
  import { guide } from "./guide.svelte.js";
  import { open } from "./open.js";
  import OnePage from "./OnePage.svelte";
  import { readCopy } from "./plan-copy.js";
  import PlanMap from "./PlanMap.svelte";
  import QuestionScreen from "./QuestionScreen.svelte";
  import { screenOf } from "./screens.js";
  import StepScreen from "./StepScreen.svelte";
  import { titleOf } from "./titles.svelte.js";
  import WelcomeBack from "./WelcomeBack.svelte";

  // A step counts when it shows, and that is before this mounts. A guide that a person opened before
  // is still in memory, so it can start at once.
  if (guide.started) guide.start();
  else onMount(() => guide.start());

  // `hash` is empty for a link that ends with its "#".
  const hash = $derived(page.url.hash || (page.url.href.endsWith("#") ? "#" : ""));
  // The build has no hash and no saved plan, so it renders the front page.
  const asked = $derived(guide.started ? screenOf(hash) : screenOf(""));
  const started = $derived(guide.started && guide.begun);
  const copy = $derived(guide.started ? readCopy(hash) : null);
  // Back can lead to a plan that the person deleted, or to a question that no longer applies.
  const screen = $derived.by(() => {
    if (asked.kind === "copy") return asked;
    if (asked.kind === "question" && !guide.questions.includes(asked.id)) {
      return screenOf(started ? "#map" : "");
    }
    return started || asked.kind === "question" ? asked : screenOf("");
  });

  const place = $derived(screen.kind === "step" ? guide.find(screen.id) : undefined);
  // A newer guide can have cut a step into smaller ones. What is left of it is the next step: a
  // later one of the same thing can need a step that is not done.
  $effect(() => {
    if (screen.kind !== "step" || place) return;
    // The step can be of an app that does not fit the phone, and the map says so.
    if (guide.blockers.length > 0) {
      open({ kind: "map" }, { replace: true });
      return;
    }
    const near = guide.next && guide.nextStep(guide.next);
    if (near) open({ kind: "step", id: near.id, stuck: false }, { replace: true });
  });
  const chapter = $derived(
    screen.kind === "done" ? guide.plan.chapters.find(({ id }) => id === screen.id) : undefined
  );

  const title = $derived(titleOf(screen, guide));
  $effect(() => {
    document.title = title;
  });

  afterNavigate(({ type }) => {
    if (type === "enter") return;
    window.scrollTo(0, 0);
    document.querySelector<HTMLElement>("[data-guide-heading]")?.focus({ preventScroll: true });
  });
</script>

<!-- While the guide is not listed, Seo.svelte says this for each screen. -->
<svelte:head>
  {#if SETUP_GUIDE_LISTED && (screen.kind !== "front" || started)}
    <meta name="robots" content="noindex" />
  {/if}
</svelte:head>

<!-- The browser takes the page right after this event, so the change cannot wait. -->
<svelte:window
  onstorage={(event) => guide.sync(event)}
  onbeforeprint={() => flushSync(() => (guide.printing = true))}
  onafterprint={() => (guide.printing = false)}
/>

<!-- As tall as the window, so the site's footer does not compete with a short question. -->
<!-- With very large text, a button is wider than a phone unless its words wrap. In a container query,
  a rem is the text size of the page; in a media query, it is that of the browser. -->
<div
  class="@container container mx-auto min-h-[calc(100svh-6rem)] max-w-5xl px-4 pb-16 @max-[18rem]:[&_[data-slot=button]]:h-auto @max-[18rem]:[&_[data-slot=button]]:max-w-full @max-[18rem]:[&_[data-slot=button]]:py-2 @max-[18rem]:[&_[data-slot=button]]:whitespace-normal"
>
  {#if screen.kind === "question"}
    {#key screen.id}<QuestionScreen id={screen.id} />{/key}
  {:else if screen.kind === "step" && place}
    {#key `${place.step.id} ${screen.stuck}`}<StepScreen {place} stuck={screen.stuck} />{/key}
  {:else if chapter && guide.finished(chapter)}
    <ChapterDone {chapter} />
  {:else if screen.kind === "complete" && guide.complete}
    <CompleteScreen />
  {:else if screen.kind === "print"}
    <OnePage />
  {:else if screen.kind === "device"}
    <DeviceScreen />
  {:else if screen.kind === "copy"}
    {#if copy}<CopyScreen {copy} />{:else}<CutLinkScreen />{/if}
  {:else if screen.kind !== "front"}
    <PlanMap />
  {:else if started}
    <WelcomeBack />
  {:else}
    <FrontPage />
  {/if}
  {#if started}
    <div
      class="mt-10 border-t border-border pt-4 print:hidden {screen.kind === 'step' ||
      screen.kind === 'print' ||
      screen.kind === 'device' ||
      screen.kind === 'copy'
        ? 'mx-auto max-w-2xl'
        : ''}"
    >
      <ClearPlan />
      <CountNote />
    </div>
  {/if}
</div>
