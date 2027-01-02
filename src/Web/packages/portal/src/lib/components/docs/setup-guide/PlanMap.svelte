<script lang="ts">
  import Check from "@lucide/svelte/icons/check";
  import ChevronRight from "@lucide/svelte/icons/chevron-right";
  import CirclePause from "@lucide/svelte/icons/circle-pause";
  import Printer from "@lucide/svelte/icons/printer";
  import Smartphone from "@lucide/svelte/icons/smartphone";
  import { tick, untrack } from "svelte";
  import { prefersReducedMotion } from "svelte/motion";
  import { MediaQuery } from "svelte/reactivity";
  import { fly } from "svelte/transition";
  import { formatList } from "@nocturne/app/utils/formatting";
  import { Button } from "@nocturne/ui/ui/button";
  import { Item } from "@nocturne/ui/ui/item";
  import { RELEASE_KNOWS_GUIDE } from "#lib/data/nocturne-release.js";
  import { endingOf } from "./ending.svelte.js";
  import { guide } from "./guide.svelte.js";
  import GuideHeading from "./GuideHeading.svelte";
  import { open } from "./open.js";
  import type { Chapter } from "./plan.js";
  import PartNeeds from "./PartNeeds.svelte";
  import { product, type StepKind } from "./products.js";
  import { isExtra } from "./progress.js";
  import type { StillOn } from "./still-on.js";
  import PhoneNote from "./PhoneNote.svelte";
  import { misfitNotes, runnerNote } from "./phone-notes.js";
  import { NO_PHONE, QUESTION_OF, voice } from "./questions.svelte.js";
  import SiteButton from "./SiteButton.svelte";
  import SetupPicture from "./SetupPicture.svelte";
  import {
    chapterFacts,
    chapterLimits,
    chapterNeeds,
    chapterResult,
    chapterWait,
    connectorAction,
    leftOutText,
    stillOnText,
    needsDomain,
    placeText,
  } from "./steps.svelte.js";
  import {
    chapterTitle,
    coveredText,
    legendText,
    misfitTitle,
    phoneText,
    waitText,
  } from "./text.svelte.js";

  const asker = $derived(guide.reading.asker);
  const plan = $derived(guide.plan);
  const next = $derived(guide.next);
  const nextStep = $derived(next && guide.nextStep(next));
  // A part that asks something can wait for the answer while the person goes on with another part.
  const instead = $derived.by(() => {
    if (!next || next.asks.length === 0) return undefined;
    if (nextStep && !guide.isDone(nextStep)) return next;
    let other = guide.nextAfter(next);
    // The first reading waits for the same answer as the part before it.
    while (other?.asks.length && other.asks.every((ask) => next.asks.includes(ask))) {
      other = guide.nextAfter(other);
    }
    return other?.asks.length === 0 ? other : undefined;
  });
  const title = (chapter: Chapter) => chapterTitle(chapter.id, guide.moves);

  const isCovered = ({ status }: Chapter) => status === "covered";
  /** The list below names the pump itself, when an app has the data of the pump. */
  const covered = $derived(
    plan.covered.some(({ what }) => what === "pump") ? [] : plan.chapters.filter(isCovered)
  );
  const leftAccounts = $derived(
    plan.leftOut.filter((account) => !guide.stillOn.some(({ what }) => what === account.what))
  );
  const cards = $derived(guide.cards);
  const allCards = $derived([...cards.now, ...cards.soon]);
  const forLater = $derived(guide.stillOn.filter(({ form }) => form === "later"));
  /** The card is gone after that, so the focus goes to what is next. */
  async function confirm({ what, form }: StillOn) {
    if (form === "glucose") guide.leftGlucoseOn(what);
    else if (form === "switches") guide.turnedSwitchesOn(what);
    else guide.turnedOff(what);
    await tick();
    const place = ['[data-still-on="now"] h2', "#map-next", "#guide-heading"]
      .map((selector) => document.querySelector<HTMLElement>(selector))
      .find((element) => element !== null);
    place?.focus();
  }
  const connectLater = $derived(
    leftAccounts.filter(({ later, lacksGlucose }) => later || lacksGlucose)
  );
  const coveredAccounts = $derived(
    leftAccounts.filter((account) => !connectLater.includes(account))
  );
  const done = $derived(plan.chapters.filter((chapter) => guide.finished(chapter)));
  const waiting = $derived(
    plan.chapters.filter(
      (chapter) =>
        // The card of the next part has its place, unless apps do not fit.
        (chapter !== next || misfits.length > 0) && !guide.finished(chapter) && !isCovered(chapter)
    )
  );
  /** The parts before the first glucose. All the others can wait. */
  const needed = $derived(waiting.filter((chapter) => !chapter.optional));
  const rest = $derived(waiting.filter((chapter) => chapter.optional));
  const openQuestions = $derived(
    guide.questions.filter((id) => !guide.answered(id) && guide.misfitsOf(id).length === 0)
  );
  const misfits = $derived(misfitNotes(guide.blockers, asker.helps));
  const leftOut = $derived(misfitNotes(guide.misfitsOf("more"), asker.helps));
  const ending = $derived(endingOf(guide));
  /** A part that only waits for these names them itself. */
  const notYet = $derived([
    ...new Set(
      plan.chapters
        .filter(({ status, waitsFor }) => status !== "not-yet" || waitsFor.length > 0)
        .flatMap((chapter) => chapter.notYet)
    ),
  ]);

  // Read one time: the plan comes together after the last question, and is still after that.
  const assembling = guide.assembling && !prefersReducedMotion.current;
  guide.assembling = false;
  /** Only the position moves, so the text is readable from the first frame. */
  const settle = (order: number) => ({
    y: assembling ? 12 : 0,
    opacity: 1,
    delay: assembling ? order * 50 : 0,
    duration: assembling ? 300 : 0,
  });
  /** Before the site is there, its own step opens it. */
  const opensSetup = $derived(guide.products.length > 0 && guide.siteReady);
  /** Why an app that sends to Nightscout must stay there for now. */
  const senderWait = $derived.by(() => {
    if (!guide.hasNightscout) return undefined;
    const waitsFor = plan.chapters.flatMap((chapter) => chapter.waitsFor);
    const isLeft = (kind: StepKind) =>
      plan.chapters.some(
        (chapter) =>
          !isExtra(chapter, guide.done) &&
          chapter.steps.some((step) => step.kind === kind && !guide.isDone(step))
      );
    const asksViewers = isLeft("check-nobody-uses-nightscout");
    const followersLeft = plan.chapters.some(
      (chapter) => chapter.id === "followers" && !guide.finished(chapter)
    );
    if (waitsFor.includes("followers") || (asksViewers && followersLeft)) {
      return "Other parts of this plan come first, because people still use Nightscout.";
    }
    const other = waitsFor.find((reason) => reason === "alerts" || reason === "new-owner");
    if (other) return waitText({ status: "not-yet", waitsFor: [other] });
    return asksViewers || isLeft("check-alerts") ? "The steps of this plan come first." : undefined;
  });
  // A phone shows only the parts that come first.
  const wide = new MediaQuery("min-width: 64rem");
  const restOpen = untrack(() => wide.current || guide.glucoseShows);

  function go(chapter: Chapter) {
    const step = guide.nextStep(chapter);
    const asks = chapter.asks[0];
    // A part can wait for an answer after its steps are done.
    if (step && !(asks && guide.isDone(step))) {
      guide.takeUp(chapter);
      open({ kind: "step", id: step.id, stuck: false });
    } else if (asks) {
      open({ kind: "question", id: QUESTION_OF[asks] });
    }
  }

  const deviceOf = (chapter: Chapter) => {
    const step = guide.nextStep(chapter);
    return step ? placeText(step, chapter.id, guide.stepReader) : "";
  };

  /** What a person selected, by name. */
  const selected = (what: "sensor" | "pump") =>
    guide.selected(what === "sensor" ? "glucose" : "pump")[0]?.title ?? "";
</script>

{#snippet state(chapter: Chapter)}
  {@const count = chapter.steps.filter((step) => guide.isDone(step)).length}
  {#if guide.finished(chapter)}
    {chapterResult(chapter, guide.stepReader)}
  {:else if guide.aside.includes(chapter.id)}
    You left this part for later.
  {:else if chapter.status !== "to-do"}
    {chapterWait(chapter, guide.hasNightscout)}
  {:else if count > 0}
    {count} of {chapter.steps.length} steps done
  {:else if isExtra(chapter, guide.done)}
    Optional. Nightscout can stay on.
  {:else}
    {deviceOf(chapter)}
  {/if}
{/snippet}

{#snippet row(chapter: Chapter, order: number)}
  {@const opens = chapter.steps.length > 0 || chapter.asks.length > 0}
  {#snippet content()}
    <span class="min-w-0 flex-1">
      <span class="block font-medium text-foreground">{title(chapter)}</span>
      <span class="mt-0.5 block text-sm text-muted-foreground">{@render state(chapter)}</span>
    </span>
    {#if guide.finished(chapter)}
      <span class="flex items-center gap-1 text-sm text-muted-foreground">
        <Check class="size-4 text-brand" aria-hidden="true" />
        Done
      </span>
    {:else if guide.aside.includes(chapter.id) || !opens}
      <span class="flex items-center gap-1 text-sm text-muted-foreground">
        <CirclePause class="size-4" aria-hidden="true" />
        Waiting
      </span>
    {:else}
      <ChevronRight class="size-4 text-muted-foreground" aria-hidden="true" />
    {/if}
  {/snippet}
  <li class="border-b border-border" in:fly|global={settle(order)}>
    {#if opens}
      <Item variant="row" size="lg" onclick={() => go(chapter)}>{@render content()}</Item>
    {:else}
      <div class="flex items-center gap-4 px-4 py-3">{@render content()}</div>
    {/if}
  </li>
{/snippet}

{#snippet rows(chapters: readonly Chapter[], first: number)}
  <ol class="mt-3 list-none border-t border-border p-0">
    {#each chapters as chapter, index (chapter.id)}
      {@render row(chapter, Math.min(first + index, 6))}
    {/each}
  </ol>
{/snippet}

{#snippet legend()}
  <p class="mt-6 text-xs text-muted-foreground">
    {legendText()}
  </p>
{/snippet}

{#snippet card(account: StillOn, when: "now" | "soon")}
  {@const text = stillOnText(account, guide.stepReader)}
  <section
    class="mt-6 rounded-xl border border-border bg-card p-6"
    aria-labelledby="map-still-on-{account.what}"
    data-still-on={when}
  >
    <p class="text-sm text-muted-foreground">{text.lead}</p>
    <h2
      id="map-still-on-{account.what}"
      class="mt-1 text-xl font-semibold outline-none"
      tabindex="-1"
    >
      {text.title}
    </h2>
    {#each text.lines as line (line)}<p class="mt-3">{line}</p>{/each}
    {#if account.step}
      {@const id = account.step}
      <Button
        size="cta"
        variant={when === "soon" ? "outline" : "default"}
        class="mt-5"
        onclick={() => open({ kind: "step", id, stuck: false })}
      >
        Open this step
      </Button>
    {:else if text.done}
      <div class="@container mt-5">
        <SiteButton
          {...connectorAction(product(account.what))}
          variant={when === "soon" ? "outline" : "default"}
          field={account === allCards.find(({ step }) => !step)}
        />
      </div>
      <Button variant="outline" size="cta" class="mt-3" onclick={() => confirm(account)}>
        {text.done}
      </Button>
    {/if}
  </section>
{/snippet}

<div class="grid grid-cols-1 gap-12 py-4 lg:grid-cols-[minmax(0,1fr)_20rem] lg:gap-20 lg:py-10">
  <div class="min-w-0">
    <GuideHeading>
      {#if guide.complete}
        {ending.title}
      {:else}
        {voice(asker, "Your plan", `The plan for ${asker.name}`, "Their plan")}
      {/if}
    </GuideHeading>

    {#if guide.asksForApp}
      <p class="mt-4 max-w-prose text-lead" data-asks-app>{phoneText()}</p>
      <Button class="mt-3" onclick={() => open({ kind: "question", id: "app" })}>
        {guide.question("app").title}
      </Button>
    {/if}
    {#if guide.unreadable && !guide.complete}
      <p class="mt-4 max-w-prose text-lead" data-unreadable>{guide.unreadable}</p>
      {#if asker.phone === NO_PHONE}
        <Button
          variant="subtle"
          size="inline"
          class="mt-2 min-h-11"
          onclick={() => open({ kind: "question", id: "phone" })}
        >
          Select a phone
        </Button>
      {:else if guide.question("app").options.length > 1}
        <Button
          variant="subtle"
          size="inline"
          class="mt-2 min-h-11"
          onclick={() => open({ kind: "question", id: "app" })}
        >
          Select another sensor app
        </Button>
      {/if}
    {/if}

    {#each cards.now as account (account.what)}{@render card(account, "now")}{/each}

    {#if misfits.length > 0}
      <section
        class="mt-6 rounded-xl border border-border bg-card p-6"
        aria-labelledby="map-misfit"
        data-misfit
      >
        <p class="text-sm text-muted-foreground">Next</p>
        <h2 id="map-misfit" class="mt-1 text-xl font-semibold">
          {misfitTitle(guide.blockers.length > 1)}
        </h2>
        {#each misfits as { reason, text } (reason.about)}
          <div class="mt-3"><PhoneNote {reason} {text} oneOfTwo={misfits.length > 1} /></div>
        {/each}
        {#if runnerNote(guide.blockers)}<p class="mt-3">{runnerNote(guide.blockers)}</p>{/if}
        {#if guide.done.length > 0}
          <p class="mt-3 text-sm text-muted-foreground">Your finished steps stay.</p>
        {/if}
        <Button
          size="cta"
          class="mt-5"
          onclick={() => open({ kind: "question", id: guide.blockers[0].question })}
        >
          Check your answers
        </Button>
      </section>
    {:else if next}
      <section
        class="mt-6 rounded-xl border border-border bg-card p-6"
        aria-labelledby="map-next"
        in:fly|global={settle(0)}
      >
        <p class="text-sm text-muted-foreground">Next</p>
        <h2 id="map-next" class="mt-1 text-xl font-semibold outline-none" tabindex="-1">
          {title(next)}
        </h2>
        {#if next.asks.length > 0}
          <p class="mt-1 text-muted-foreground">
            The guide cannot say how, because you left a question open.
          </p>
          <div class="mt-5 flex flex-wrap gap-2">
            {#each next.asks as ask (ask)}
              <Button size="cta" onclick={() => open({ kind: "question", id: QUESTION_OF[ask] })}>
                {guide.question(QUESTION_OF[ask]).title}
              </Button>
            {/each}
          </div>
          {#if instead}
            <Button
              variant="subtle"
              size="inline"
              class="mt-3 min-h-11"
              onclick={() => {
                const step = guide.nextStep(instead);
                if (step) open({ kind: "step", id: step.id, stuck: false });
              }}
            >
              Go on without an answer
            </Button>
          {/if}
        {:else}
          <p class="mt-1 text-muted-foreground">
            At the end: {chapterResult(next, guide.stepReader)}
          </p>
          <PartNeeds groups={chapterNeeds(next, guide.reading.selections.hosting)} />
          {#if needsDomain(next, (step) => guide.isDone(step))}
            <p class="mt-3 text-sm text-muted-foreground" data-domain>
              Your server also needs a domain name. A free one is sufficient. The first server step
              has the full list.
            </p>
          {/if}
          {#if chapterFacts(next)}
            <div class="mt-4 space-y-1 text-sm" data-facts>
              {#each chapterFacts(next) as fact (fact)}<p>{fact}</p>{/each}
            </div>
          {/if}
          {#each chapterLimits(next) as limit (limit)}
            <p class="mt-4 text-sm">{limit}</p>
          {/each}
          <div class="mt-6 flex flex-wrap items-center gap-x-4 gap-y-2">
            <Button
              size="cta"
              variant={cards.now.length > 0 ? "outline" : "default"}
              onclick={() => go(next)}
            >
              {next.steps.some((step) => guide.isDone(step)) ? "Continue" : "Start this part"}
            </Button>
            <span class="text-sm text-muted-foreground">{deviceOf(next)}</span>
          </div>
        {/if}
      </section>
      {#each cards.soon as account (account.what)}{@render card(account, "soon")}{/each}
    {:else if guide.complete}
      <div class="mt-4 max-w-prose space-y-2 text-lead text-muted-foreground">
        {#each ending.lines as line (line)}<p>{line}</p>{/each}
      </div>
    {:else}
      <p class="mt-4 max-w-prose text-lead text-muted-foreground">
        You left the other parts for later. Everything that you finished continues to work.
      </p>
    {/if}

    <details class="mt-8 lg:hidden">
      <summary class="w-fit cursor-pointer rounded-sm py-2 font-medium">
        <h2 class="inline">See the picture of the setup</h2>
      </summary>
      <div class="mt-4"><SetupPicture status /></div>
      {@render legend()}
    </details>

    {#if needed.length > 0}
      <section class="mt-10" aria-labelledby="map-needed">
        <h2 id="map-needed" class="text-lg font-semibold">
          {plan.safeToStopAfter ? "After that, until glucose shows" : "After that"}
        </h2>
        {@render rows(needed, 1)}
      </section>
    {/if}

    {#if rest.length > 0}
      {#if plan.safeToStopAfter}
        <p class="mt-6 max-w-prose text-lead" in:fly|global={settle(needed.length + 1)}>
          {#if guide.glucoseShows}
            Glucose shows in Nocturne. You can stop here for as long as you want.
          {:else}
            Glucose then shows in Nocturne, and you can stop there. The other parts can wait.
          {/if}
        </p>
      {/if}
      <details class="mt-8" open={restOpen}>
        <summary class="w-fit cursor-pointer rounded-sm py-2 text-lg font-semibold">
          <h2 class="inline">Later, if you want ({rest.length})</h2>
        </summary>
        {@render rows(rest, needed.length + 2)}
      </details>
    {/if}

    {#if done.length > 0}
      <details class="mt-8" open={!next}>
        <summary class="w-fit cursor-pointer rounded-sm py-2 text-lg font-semibold">
          <h2 class="inline">Done ({done.length})</h2>
        </summary>
        {@render rows(done, 0)}
      </details>
    {/if}

    {#if plan.covered.length + coveredAccounts.length + covered.length > 0}
      <section class="mt-10" aria-labelledby="map-covered">
        <h2 id="map-covered" class="text-lg font-semibold">Already covered</h2>
        <dl class="mt-3 space-y-3">
          {#each plan.covered as { what, by } (what)}
            {@const name =
              what === "sensor" || what === "pump" ? selected(what) : product(what).name}
            <div>
              <dt class="font-medium">{name}</dt>
              <dd class="text-sm text-muted-foreground">{coveredText(name, product(by).name)}</dd>
            </div>
          {/each}
          {#each coveredAccounts as account (account.what)}
            <div data-left-off>
              <dt class="font-medium">{product(account.what).name}</dt>
              {#each leftOutText(account) as line (line)}
                <dd class="text-sm text-muted-foreground">{line}</dd>
              {/each}
            </div>
          {/each}
          {#each covered as chapter (chapter.id)}
            {#if chapter.coveredBy}
              <div>
                <dt class="font-medium">{title(chapter)}</dt>
                <dd class="text-sm text-muted-foreground">
                  {product(chapter.coveredBy).name} already brings this data.
                </dd>
              </div>
            {/if}
          {/each}
        </dl>
      </section>
    {/if}

    {#each forLater as account (account.what)}
      {@const text = stillOnText(account, guide.stepReader)}
      <section class="mt-10" aria-labelledby="map-later-{account.what}" data-for-later>
        <h2 id="map-later-{account.what}" class="text-lg font-semibold">{text.title}</h2>
        {#each text.lines as line (line)}
          <p class="mt-1 max-w-prose text-sm text-muted-foreground">{line}</p>
        {/each}
      </section>
    {/each}

    {#if connectLater.length > 0}
      <section class="mt-10" aria-labelledby="map-connect-later">
        <h2 id="map-connect-later" class="text-lg font-semibold">
          {connectLater.some(({ later }) => later) ? "Connect later" : "Only for the glucose"}
        </h2>
        <dl class="mt-3 space-y-3">
          {#each connectLater as account (account.what)}
            <div data-left-off>
              <dt class="font-medium">{product(account.what).name}</dt>
              {#each leftOutText(account) as line (line)}
                <dd class="text-sm text-muted-foreground">{line}</dd>
              {/each}
            </div>
          {/each}
        </dl>
      </section>
    {/if}

    {#if leftOut.length > 0}
      <section class="mt-10" aria-labelledby="map-left-out" data-left-out>
        <h2 id="map-left-out" class="text-lg font-semibold">Not in this plan</h2>
        {#each leftOut as { reason, text } (reason.about)}
          <div class="mt-3 max-w-prose text-sm text-muted-foreground">
            <PhoneNote {reason} text="{text} The plan is complete without it." />
          </div>
        {/each}
        <Button
          variant="subtle"
          size="inline"
          class="mt-2 min-h-11"
          onclick={() => open({ kind: "question", id: "more" })}
        >
          Select other apps
        </Button>
      </section>
    {/if}

    {#if notYet.length > 0}
      <section class="mt-10" aria-labelledby="map-not-yet">
        <h2 id="map-not-yet" class="text-lg font-semibold">Not possible yet</h2>
        <ul class="mt-3 list-none space-y-3 p-0">
          {#each notYet as id (id)}
            <li>
              <span class="block font-medium">{product(id).name}</span>
              <span class="block text-sm text-muted-foreground">
                Nocturne has no way for it yet. The other parts work without it.
              </span>
            </li>
          {/each}
        </ul>
      </section>
    {/if}

    {#if openQuestions.length > 0}
      <section class="mt-10" aria-labelledby="map-open">
        <h2 id="map-open" class="text-lg font-semibold">Questions you left open</h2>
        <p class="mt-1 text-sm text-muted-foreground">An answer makes the plan more exact.</p>
        <ul class="mt-2 list-none p-0">
          {#each openQuestions as id (id)}
            <li>
              <Button
                variant="link-underlined"
                size="inline"
                class="min-h-11"
                onclick={() => open({ kind: "question", id })}
              >
                {guide.question(id).title}
              </Button>
            </li>
          {/each}
        </ul>
      </section>
    {/if}

    <details class="mt-10">
      <summary class="w-fit cursor-pointer rounded-sm py-2 font-medium">
        <h2 class="inline">Change an answer</h2>
      </summary>
      <ul class="mt-3 list-none border-t border-border p-0">
        {#each guide.questions as id (id)}
          <li class="border-b border-border">
            <Item variant="row" size="lg" onclick={() => open({ kind: "question", id })}>
              <span class="min-w-0 flex-1">
                <span class="block text-sm text-muted-foreground">{guide.question(id).title}</span>
                <span class="block">
                  {formatList(guide.selected(id).map((option) => option.title)) ||
                    (guide.misfitsOf(id).length > 0 ? "Select again" : "No answer")}
                </span>
              </span>
              <span class="text-sm underline underline-offset-4">Change</span>
            </Item>
          </li>
        {/each}
      </ul>
    </details>

    <section class="mt-10 border-t border-border pt-6" aria-labelledby="map-take">
      <h2 id="map-take" class="text-lg font-semibold">Take your plan with you</h2>
      <div class="mt-3 flex flex-wrap gap-3">
        <Button variant="outline" onclick={() => open({ kind: "device" })}>
          <Smartphone aria-hidden="true" />
          Continue on another device
        </Button>
        <Button variant="outline" onclick={() => open({ kind: "print" })}>
          <Printer aria-hidden="true" />
          One page to print
        </Button>
      </div>
      {#if opensSetup}
        <div class="mt-6 max-w-prose">
          {#if RELEASE_KNOWS_GUIDE}
            <p class="mb-3 text-sm text-muted-foreground">
              Your Nocturne can show what is left of the plan. It asks you before it uses the plan.
            </p>
          {/if}
          {#if senderWait}
            <p class="mb-3 text-sm">
              Do not connect an app that sends to Nightscout yet. {senderWait}
            </p>
          {/if}
          <SiteButton
            label={RELEASE_KNOWS_GUIDE ? "Open my site with this plan" : "Open my site"}
            field={allCards.every(({ step }) => step)}
            path="/setup"
            setup="start"
            variant="outline"
          />
        </div>
      {/if}
    </section>
  </div>

  <aside class="hidden lg:block" aria-label="Your setup">
    <div class="sticky top-28">
      <SetupPicture status />
      {@render legend()}
    </div>
  </aside>
</div>
