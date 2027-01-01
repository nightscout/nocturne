<script lang="ts">
  import ArrowLeft from "@lucide/svelte/icons/arrow-left";
  import ExternalLink from "@lucide/svelte/icons/external-link";
  import Laptop from "@lucide/svelte/icons/laptop";
  import Printer from "@lucide/svelte/icons/printer";
  import Server from "@lucide/svelte/icons/server";
  import Smartphone from "@lucide/svelte/icons/smartphone";
  import { onMount, untrack } from "svelte";
  import { Button } from "@nocturne/ui/ui/button";
  import { watchEngaged } from "#lib/components/docs/engaged.js";
  import DocsSiteField from "#lib/components/docs/site/DocsSiteField.svelte";
  import Screenshot from "#lib/components/docs/Screenshot.svelte";
  import { docsSite } from "#lib/components/docs/site/site.svelte.js";
  import { guide, type StepPlace } from "./guide.svelte.js";
  import GuideHeading from "./GuideHeading.svelte";
  import { open } from "./open.js";
  import { isExtra } from "./progress.js";
  import CopyLine from "./CopyLine.svelte";
  import InstallPart from "./InstallPart.svelte";
  import { endPart } from "./part-end.js";
  import PartNeeds from "./PartNeeds.svelte";
  import ReadingPicture from "./ReadingPicture.svelte";
  import SiteAddress from "./SiteAddress.svelte";
  import SiteButton from "./SiteButton.svelte";
  import {
    chapterReason,
    placeText,
    reasonStep,
    stepLimits,
    stepNeeds,
    stepText,
  } from "./steps.svelte.js";
  import StuckHelp from "./StuckHelp.svelte";
  import { chapterTitle } from "./text.svelte.js";
  import type { StepAction } from "./types.js";
  import ViewersScreen from "./ViewersScreen.svelte";

  interface Props {
    place: StepPlace;
    stuck: boolean;
  }

  let { place, stuck }: Props = $props();

  const step = $derived(place.step);
  const chapter = $derived(place.chapter);
  const steps = $derived(chapter.steps);
  const text = $derived(stepText(step, chapter.id, guide.stepReader));
  const device = $derived(placeText(step, chapter.id, guide.stepReader));
  const hasChat = $derived(guide.reading.asker.chats.length > 0);
  const DeviceIcon = $derived(
    text.device === "here" || text.device === "computer"
      ? Laptop
      : text.device === "server"
        ? Server
        : Smartphone
  );
  const instead = $derived(
    text.needs && guide.questions.includes(text.needs.question) && !hasChat ? text.needs : undefined
  );
  /** The steps in a row on this device, said one time, when the person must fetch it. */
  const run = $derived.by(() => {
    const deviceOf = (index: number) =>
      steps[index] && stepText(steps[index], chapter.id, guide.stepReader).device;
    if (place.index === 0 || deviceOf(place.index - 1) === text.device) return 0;
    let end = place.index;
    while (deviceOf(end) === text.device) end++;
    return end - place.index;
  });

  /** The answer is about other people and not about a screen. */
  const asksViewers = $derived(step.kind === "check-nobody-uses-nightscout");
  const setup = $derived(text.action && "path" in text.action ? text.action.setup : undefined);
  // A person who goes on in the setup has it open. Without the address, a button cannot help.
  const action = $derived(setup === "go-on" && docsSite.host === null ? undefined : text.action);
  // Read one time: a part of an address can be a valid one, and the field must not go away then.
  const asksAddress = untrack(() => docsSite.host === null);
  const waysNeedAddress = $derived(
    [action, ...(text.ways ?? []).map((way) => way.action)].some((to) => to && "path" in to)
  );
  let opened = $state(false);
  /** After the main button, "I see this" is the main thing to do. */
  const looks = $derived(
    text.install
      ? text.install.domain === undefined || docsSite.host !== null
      : (!action && !text.ways?.every((way) => way.action)) || opened
  );
  /** "Continue" after another part jumps over the plan, which says the same. */
  const needs = $derived(
    chapter.optional ? stepNeeds(step, chapter, guide.reading.selections.hosting) : []
  );
  const reason = $derived(
    chapter.optional && reasonStep(chapter)?.id === step.id
      ? chapterReason(chapter, guide.stepReader)
      : undefined
  );
  /** A part after the first glucose can wait, also when it is not finished. */
  const canWait = $derived(
    chapter.optional && !isExtra(chapter, guide.done) && !guide.finished(chapter) && !asksViewers
  );

  // Each step and its help are a screen of their own, so this runs one time for each.
  onMount(() => {
    guide.opened(place, stuck && !asksViewers);
    const timer = watchEngaged(() => guide.used(place.chapter));
    const keep = () => guide.keepTimes();
    window.addEventListener("pagehide", keep);
    // A phone can close a tab in the background without another event.
    document.addEventListener("visibilitychange", keep);
    return () => {
      timer.stop();
      keep();
      window.removeEventListener("pagehide", keep);
      document.removeEventListener("visibilitychange", keep);
    };
  });

  function proceed() {
    guide.finish(step);
    if (step.kind === "make-alert-rule" && guide.asksChat) {
      open({ kind: "question", id: "chat" });
      return;
    }
    const following = steps.slice(place.index + 1).find((other) => !guide.isDone(other));
    if (following) {
      open({ kind: "step", id: following.id, stuck: false });
      return;
    }
    // There is no good place to stop between a new server, which anybody can claim, and its site, or
    // between the new site and its first reading.
    const next = guide.nextAfter(chapter);
    const goesOn =
      step.kind === "install-server"
        ? next?.id === "site"
        : chapter.id === "site" && next?.id === "first-reading";
    const first = goesOn && next ? guide.nextStep(next) : undefined;
    if (first) {
      open({ kind: "step", id: first.id, stuck: false });
      return;
    }
    endPart(chapter);
  }

  function leave() {
    guide.setAside(chapter);
    open({ kind: "map" });
  }

  function back() {
    if (stuck) open({ kind: "step", id: step.id, stuck: false });
    else if (place.index === 0) open({ kind: "map" });
    else open({ kind: "step", id: steps[place.index - 1].id, stuck: false });
  }
</script>

{#snippet opener(target: StepAction, field: boolean)}
  {#if "href" in target}
    <Button
      size="cta"
      variant={looks || (text.ways && action) ? "outline" : "default"}
      href={target.href}
      target="_blank"
      rel="external noopener noreferrer"
      onclick={() => (opened = true)}
    >
      {target.label}
      <ExternalLink aria-hidden="true" />
    </Button>
  {:else}
    <SiteButton
      label={target.label}
      path={target.path}
      setup={target.setup}
      {field}
      variant={looks ? "outline" : "default"}
      code={target.setup !== "go-on"}
      onopen={() => (opened = true)}
    />
  {/if}
{/snippet}

<div class="mx-auto max-w-2xl py-4 lg:py-10">
  <div class="flex items-center justify-between gap-4 text-sm text-muted-foreground">
    <p class="min-w-0 wrap-anywhere">
      {#if steps.length > 1}
        {chapterTitle(chapter.id, guide.moves)}: step {place.index + 1} of {steps.length}
      {:else}
        {chapterTitle(chapter.id, guide.moves)}
      {/if}
    </p>
    <Button
      variant="subtle"
      size="inline"
      class="min-h-11 shrink-0"
      onclick={() => open({ kind: "map" })}
    >
      My plan
    </Button>
  </div>

  <div class="mt-6">
    {#if stuck && asksViewers}
      <ViewersScreen {chapter} onmoved={proceed} onleave={leave} />
    {:else if stuck}
      <p class="mb-2 text-muted-foreground">{text.title}</p>
      <GuideHeading>{text.stops ? "Where did you stop?" : "What do you see?"}</GuideHeading>
      <div class="mt-4"><StuckHelp {step} {chapter} onfixed={proceed} /></div>
    {:else}
      <p class="mb-3 flex items-center gap-2 font-medium">
        <DeviceIcon class="size-5 text-muted-foreground" aria-hidden="true" />
        {device}
      </p>
      <GuideHeading>{text.title}</GuideHeading>
      <div class="wrap-break-word mt-4 max-w-prose space-y-2 text-muted-foreground">
        {#if run > 1 && text.device !== "here"}
          <p class="text-foreground">You need this device for the next {run} steps.</p>
        {/if}
        {#if reason}<p>{reason}</p>{/if}
        {#each text.body as line (line)}
          <p>{line}</p>
        {/each}
        {#if text.access}
          <p id="step-access">{text.access.lead}</p>
          <ul class="list-disc space-y-1 pl-5 text-foreground" aria-labelledby="step-access">
            {#each text.access.rows as { permission, level } (permission)}
              <li>{permission}: {level}</li>
            {/each}
          </ul>
          {#each text.access.then as line (line)}
            <p>{line}</p>
          {/each}
        {/if}
        {#each stepLimits(step, chapter) as limit (limit)}
          <p class="text-foreground">{limit}</p>
        {/each}
      </div>
      <PartNeeds groups={needs} />
      {#if text.site}<SiteAddress />{/if}
      {#if text.copies}
        <div class="mt-6 max-w-prose"><CopyLine {...text.copies} /></div>
      {/if}

      {#if text.asked}
        <h2 class="mt-8 text-sm font-medium">
          What {text.askedBy ?? "Nocturne"} asks, and what to answer
        </h2>
        <ol class="mt-3 list-none border-t border-border p-0">
          {#each text.asked as { asks, answer, permanent } (asks)}
            <li
              class="border-b border-border py-3 last:border-b-0 sm:grid sm:grid-cols-[14rem_minmax(0,1fr)] sm:gap-6"
            >
              <span class="block text-sm text-muted-foreground">{asks}</span>
              <span class="mt-0.5 block wrap-anywhere sm:mt-0">
                {answer}
                {#if permanent}<strong>{permanent}</strong>{/if}
              </span>
            </li>
          {/each}
        </ol>
        <Button
          variant="subtle"
          size="inline"
          class="mt-3 min-h-11"
          onclick={() => open({ kind: "print" })}
        >
          <Printer aria-hidden="true" />
          One page to print
        </Button>
      {/if}

      {#if text.picture?.kind === "screenshot" && !text.picture.opened}
        <Screenshot id={text.picture.id} class="my-6" />
      {/if}

      {#if text.install}<InstallPart install={text.install} />{/if}

      {#if text.ways}
        <!-- One field for both ways, because a page can have only one. -->
        {#if asksAddress && waysNeedAddress}
          <DocsSiteField class="mt-6 max-w-sm" />
        {/if}
        <ul class="mt-6 grid list-none gap-4 p-0 sm:grid-cols-2">
          {#each text.ways as way (way.title)}
            <!-- The buttons share a line of the grid, so a code that opens below one moves none of them. -->
            <li
              class="row-span-3 grid grid-rows-subgrid justify-items-start gap-y-0 rounded-lg border border-border p-4"
            >
              <h2 class="font-medium">{way.title}</h2>
              <div class="mt-2 mb-4 space-y-2 text-sm text-muted-foreground">
                {#each way.body as line (line)}<p>{line}</p>{/each}
              </div>
              <div class="min-w-0">
                {#if way.action}{@render opener(way.action, false)}{/if}
              </div>
            </li>
          {/each}
        </ul>
      {/if}
      {#if action}
        <div class="mt-6">{@render opener(action, !text.ways && !text.site)}</div>
      {/if}
      {#if text.picture?.kind === "screenshot" && text.picture.opened}
        <Screenshot id={text.picture.id} class="my-6" />
      {/if}
      {#if instead}
        <Button
          class="mt-4"
          size="cta"
          variant="outline"
          onclick={() => open({ kind: "question", id: instead.question })}
        >
          {instead.label}
        </Button>
      {/if}

      <section class="mt-8 border-t border-border pt-6" aria-labelledby="step-sees">
        {#if asksViewers}
          <h2 id="step-sees" class="sr-only">Your answer</h2>
        {:else}
          <h2 id="step-sees" class="text-sm font-medium text-muted-foreground">
            When it works, you see
          </h2>
          <p class="mt-1 text-lg">{text.sees}</p>
        {/if}
        {#if text.picture?.kind === "reading"}<ReadingPicture />{/if}
        <div class="mt-5 flex flex-wrap gap-2">
          <Button size="cta" variant={looks ? "default" : "outline"} onclick={proceed}>
            {asksViewers ? "Nobody uses it now" : "I see this"}
          </Button>
          <Button
            size="cta"
            variant="ghost-muted"
            onclick={() => open({ kind: "step", id: step.id, stuck: true })}
          >
            {asksViewers ? "Someone still uses it" : "It does not look like this"}
          </Button>
        </div>
      </section>
    {/if}
  </div>

  <div class="mt-10 flex flex-wrap items-center gap-x-4 gap-y-2">
    <Button variant="ghost-muted" onclick={back}>
      <ArrowLeft aria-hidden="true" />
      Back
    </Button>
    {#if canWait}
      <Button variant="ghost-muted" onclick={leave}>Leave this part for later</Button>
    {/if}
  </div>
</div>
