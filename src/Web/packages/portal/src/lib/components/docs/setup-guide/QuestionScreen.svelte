<script lang="ts">
  import ArrowLeft from "@lucide/svelte/icons/arrow-left";
  import Search from "@lucide/svelte/icons/search";
  import { tick, untrack } from "svelte";
  import { Button } from "@nocturne/ui/ui/button";
  import { Checkbox } from "@nocturne/ui/ui/checkbox";
  import { Input } from "@nocturne/ui/ui/input";
  import * as InputGroup from "@nocturne/ui/ui/input-group";
  import { Label } from "@nocturne/ui/ui/label";
  import { RadioGroup } from "@nocturne/ui/ui/radio-group";
  import { formatList } from "@nocturne/app/utils/formatting";
  import ChoiceCard from "@nocturne/app/components/wizard/ChoiceCard.svelte";
  import ChoiceWash from "@nocturne/app/components/wizard/ChoiceWash.svelte";
  import { guide, NAME_LENGTH } from "./guide.svelte.js";
  import GuideHeading from "./GuideHeading.svelte";
  import NodeTile from "./NodeTile.svelte";
  import { endPart } from "./part-end.js";
  import { misfitNotes, noteOf, runnerNote } from "./phone-notes.js";
  import PictureStrip from "./PictureStrip.svelte";
  import { open } from "./open.js";
  import PhoneNote from "./PhoneNote.svelte";
  import {
    answerElsewhere,
    endingService,
    noAnswerText,
    phoneFor,
    phoneQuestion,
    searched,
  } from "./questions.svelte.js";
  import SetupPicture from "./SetupPicture.svelte";
  import {
    chapterTitle,
    endingText,
    phoneReason,
    shortListText,
    type PhoneReason,
  } from "./text.svelte.js";
  import { QUESTION_IDS, type Option, type QuestionId } from "./types.js";

  interface Props {
    id: QuestionId;
  }

  let { id }: Props = $props();

  const uid = $props.id();
  /** A list this long shows its search field; a shorter one has a button for it. */
  const LONG = 5;

  // A person with a plan looks at an answer or changes it, and the plan waits until they save it.
  const editing = untrack(() => guide.mapped);
  const answeredBefore = untrack(() => guide.answered(id));
  let draft = $state(untrack(() => [...(guide.answers[id] ?? [])]));
  let draftName = $state(untrack(() => guide.name));

  const current = $derived(guide.question(id));
  /** A part of the plan asks this, so it has no place in the row of questions before the plan. */
  const inPart = $derived(current.topic === undefined);
  const chosen = $derived(
    (editing ? draft : (guide.answers[id] ?? [])).filter((answer) =>
      current.options.some((option) => option.id === answer)
    )
  );
  /** A person with a chat app says who runs their site, because that person sets up the bot. */
  const isForBot = () =>
    id === "hosting" && guide.reading.asker.hasSite && guide.reading.asker.chats.length > 0;
  /** The part asks it now, and nobody changes an old answer. */
  const asked = untrack(
    () =>
      (id === "chat" && (guide.asksChat || guide.asksHosting)) ||
      (isForBot() && !guide.answered(id))
  );
  /** The phone of an earlier answer, for a question about apps. */
  const reasonFor = (question: QuestionId): PhoneReason | undefined => {
    const { asker } = guide.reading;
    const phone = phoneFor(question, asker);
    return phone && { about: phoneQuestion(question, asker), phone, helps: asker.helps };
  };
  const reason = $derived(reasonFor(id));
  const misfits = $derived(guide.misfitsOf(id));
  const helps = $derived(guide.reading.asker.helps);
  const [misfitNote] = $derived(misfitNotes(misfits, helps));
  const keepRunner = $derived(runnerNote(misfits));
  /** The apps of other questions that do not fit with this answer. */
  const unfitting = $derived(guide.misfitsWith(id, chosen));
  const undone = $derived(editing && !asked ? guide.undoneBy(id, chosen) : []);
  const forOther = $derived(
    editing
      ? id === "who" && (chosen.includes("caregiver") || chosen.includes("helper"))
      : id === "who" && !guide.reading.asker.self
  );
  const topic = $derived(guide.topics.findIndex((topic) => topic === current.topic) + 1);
  /** How much of this part's bar is full: a follow-up question fills the next piece of it. */
  const share = $derived.by(() => {
    const together = QUESTION_IDS.filter((other) => guide.question(other).topic === current.topic);
    return ((together.indexOf(id) + 1) / together.length) * 100;
  });

  let addsSteps = false;

  let query = $state("");
  let searching = $state(false);
  let helping = $state(false);
  let searchField = $state<HTMLInputElement | null>(null);
  let nameField = $state<HTMLElement | null>(null);
  let help = $state<HTMLElement | null>(null);

  const isLong = $derived(!inPart && current.options.length >= LONG);
  const showsSearch = $derived(searching || isLong);
  const shown = $derived(searched(current.options, query));
  const isSearch = $derived(query.trim().length >= 2);
  const otherPhone = $derived(current.otherPhone ?? []);
  const foundOther = $derived(isSearch ? searched(otherPhone, query) : []);
  const groups = $derived([...new Set(shown.map((option) => option.group))]);
  // Someone who types "Loop" at the first question learns that it comes later.
  const elsewhere = $derived(
    !isSearch || shown.length > 0 || foundOther.length > 0
      ? undefined
      : answerElsewhere(id, query, guide.reading.asker)
  );

  const ending = $derived(
    isSearch && shown.length === 0 && !elsewhere ? endingService(query) : undefined
  );

  /** What a search found for another phone, here or at another question. */
  const found = $derived.by(() => {
    if (reason && foundOther.length > 0) return noteOf(foundOther, reason);
    const why = elsewhere?.otherPhone ? reasonFor(elsewhere.id) : undefined;
    return elsewhere && why && noteOf([elsewhere], why);
  });
  const shortList = $derived(
    reason && !isSearch && otherPhone.length > 0 && misfits.length === 0
      ? { reason, text: shortListText(reason) }
      : undefined
  );

  /** Why the question is back, for the group of answers. */
  const describedBy = $derived(
    [misfitNote && !found && `${uid}-misfit`, keepRunner && `${uid}-runner`]
      .filter(Boolean)
      .join(" ") || undefined
  );

  function choose(options: string[]) {
    if (editing) draft = options;
    // The apps that do not fit stay until the person goes on.
    else
      guide.answer(
        id,
        current.several ? [...options, ...misfits.map((m) => m.option.id)] : options
      );
  }

  /** The logo on the card, which goes into the picture at the top of a phone. */
  function rememberCard(card: Element | null | undefined) {
    guide.travelsFrom = card?.querySelector("[data-tile]")?.getBoundingClientRect();
  }

  function toggle(option: Option, on: boolean) {
    if (!on) {
      choose(chosen.filter((answer) => answer !== option.id));
      return;
    }
    rememberCard(document.getElementById(`${uid}-${option.id}`)?.closest("label"));
    const kept = option.alone
      ? []
      : chosen.filter((answer) => !current.options.find(({ id }) => id === answer)?.alone);
    choose([...kept, option.id]);
  }

  /** The name field opens below the answers, where the buttons of a phone can cover it. */
  async function chooseOne(value: string) {
    rememberCard(document.getElementById(`${uid}-card-${value}`));
    choose([value]);
    await tick();
    nameField?.scrollIntoView({ block: "nearest" });
  }

  function proceed() {
    const next = guide.after(id);
    guide.returnTo = undefined;
    if (next) {
      open({ kind: "question", id: next });
      return;
    }
    const step = id === "chat" || isForBot() ? guide.chatStep() : undefined;
    const alerts = guide.plan.chapters.find((chapter) => chapter.id === "alerts");
    if (step && addsSteps) open({ kind: "step", id: step.id, stuck: false });
    else if (asked && alerts && guide.finished(alerts)) endPart(alerts);
    else {
      guide.reachMap();
      open({ kind: "map" });
    }
  }

  /** The apps for another phone go out of the answer when the person goes on without them. */
  function goOn() {
    if (misfits.length > 0) guide.answer(id, chosen);
    proceed();
  }

  function save() {
    const before = guide.answers[id] ?? [];
    addsSteps = chosen.some((answer) => !before.includes(answer));
    guide.answer(id, chosen);
    if (id === "who") guide.call(draftName);
    proceed();
  }

  /** To leave it open would delete the app, which fits again when the phone changes back. */
  const waitsLater = $derived(misfits.length > 0);

  function keep() {
    if (answeredBefore || waitsLater) open({ kind: "map" });
    else leaveOpen();
  }

  function back() {
    if (asked && id === "hosting") {
      open(guide.asksHosting ? { kind: "question", id: "chat" } : { kind: "map" });
      return;
    }
    const rule = asked && guide.plan.chapters.flatMap(({ steps }) => steps);
    const step = rule && rule.find(({ kind }) => kind === "make-alert-rule");
    if (step) {
      open({ kind: "step", id: step.id, stuck: false });
      return;
    }
    const previous = guide.before(id);
    if (previous) open({ kind: "question", id: previous });
    else open({ kind: "front" });
  }

  function leaveOpen() {
    guide.leaveOpen(id);
    // The bot has steps that need no answer.
    addsSteps = asked;
    proceed();
  }

  /** The group itself moves only the focus while nothing is selected, and a radio group selects. */
  function selectFocused({ key, altKey, ctrlKey, metaKey }: KeyboardEvent) {
    // With one of these, an arrow is a shortcut of the browser, such as Back.
    if (altKey || ctrlKey || metaKey) return;
    const focused = document.activeElement?.closest<HTMLElement>("[role=radio]")?.dataset.value;
    if (chosen.length === 0 && /^Arrow/.test(key) && focused) void chooseOne(focused);
  }

  async function startSearch() {
    searching = true;
    await tick();
    searchField?.focus();
  }

  async function toggleHelp() {
    helping = !helping;
    await tick();
    if (!helping) return;
    help?.focus({ preventScroll: true });
    help?.scrollIntoView({ block: "nearest" });
  }
</script>

{#snippet content(option: Option)}
  <!-- With very large text on a phone, the words go below the logo and have the whole card. -->
  <span
    class="flex items-center gap-3 pr-7 @max-[18rem]:flex-col @max-[18rem]:items-start @max-[18rem]:pr-0"
  >
    {#if option.logo || option.icon}
      <span data-tile><NodeTile node={option} /></span>
    {/if}
    <span class="min-w-0">
      <span class="block font-medium text-foreground wrap-anywhere">{option.title}</span>
      {#if option.description}
        <span class="mt-0.5 block text-sm text-muted-foreground">{option.description}</span>
      {/if}
      {#each option.facts as fact (fact)}
        <span class="mt-1 block text-sm text-muted-foreground">{fact}</span>
      {/each}
    </span>
  </span>
{/snippet}

{#snippet backButton()}
  <Button size="lg" variant="ghost-muted" class="ml-auto" onclick={back}>
    <ArrowLeft aria-hidden="true" />
    Back
  </Button>
{/snippet}

{#snippet unsure()}
  <div class="mt-3 flex flex-wrap gap-x-6 gap-y-2">
    <Button
      variant="subtle"
      size="inline"
      class="min-h-11"
      aria-expanded={helping}
      aria-controls="{uid}-help"
      onclick={toggleHelp}
    >
      I'm not sure
    </Button>
    {#if !showsSearch && !inPart && !asked}
      <Button variant="subtle" size="inline" class="min-h-11" onclick={startSearch}>
        <Search aria-hidden="true" />
        Search
      </Button>
    {/if}
  </div>
  <div id="{uid}-help" bind:this={help} tabindex="-1" class="scroll-mb-28 outline-none">
    {#if helping}
      <div class="mt-2 max-w-prose rounded-lg bg-muted/50 p-4">
        <p class="font-medium">That is fine.</p>
        {#each current.help as line (line)}
          <p class="mt-2 text-sm text-muted-foreground">{line}</p>
        {/each}
        {#if id === "server"}
          <!-- A person who does not know the server probably has none. -->
          <div class="mt-4 flex flex-wrap gap-2">
            <Button variant="outline" onclick={() => open({ kind: "question", id: "hosting" })}>
              Let a provider run it
            </Button>
            <Button variant="outline" onclick={() => chooseOne("oracle-cloud")}>
              Make a free server
            </Button>
          </div>
        {:else if
          !editing ||
          (asked && !inPart) ||
          id === "viewer" ||
          (misfits.length > 0 && chosen.length === 0)
        }
          <Button class="mt-4" variant="outline" onclick={leaveOpen}>
            Continue without an answer
          </Button>
        {/if}
      </div>
    {/if}
  </div>
{/snippet}

<div class="grid grid-cols-1 gap-16 py-4 lg:grid-cols-[minmax(0,1fr)_20rem] lg:gap-20 lg:py-10">
  <div class="min-w-0">
    <div class="flex flex-wrap items-center justify-between gap-x-4 gap-y-3">
      <p class="shrink-0 text-sm text-muted-foreground">
        {#if asked}
          {chapterTitle("alerts")}
        {:else if editing}
          Change your plan
        {:else}
          Part {topic} of {guide.topics.length}
        {/if}
      </p>
      <div class="lg:hidden"><PictureStrip /></div>
    </div>
    {#if !editing}
      <div class="mt-3 flex gap-1" aria-hidden="true">
        {#each guide.topics as name, index (name)}
          <span
            class="h-1 flex-1 overflow-hidden rounded-full bg-muted forced-colors:h-2 forced-colors:border"
          >
            <span
              class="block h-full w-(--share) rounded-full bg-brand forced-colors:bg-system-text"
              style:--share="{index + 1 < topic ? 100 : index + 1 === topic ? share : 0}%"
            ></span>
          </span>
        {/each}
      </div>
    {/if}

    <div class="mt-8">
      <GuideHeading>{current.title}</GuideHeading>
      {#if current.lead}
        <p id="{uid}-lead" class="mt-2 text-muted-foreground">{current.lead}</p>
      {/if}
    </div>

    {#if misfitNote && !found}
      <div class="mt-6 max-w-prose rounded-lg bg-muted/50 px-4 pt-4 pb-2" data-misfit>
        <h2 class="font-medium">Select again</h2>
        <div class="mt-1 text-sm">
          <PhoneNote {...misfitNote} from={id} id="{uid}-misfit" />
          {#if keepRunner}<p id="{uid}-runner" class="mb-2">{keepRunner}</p>{/if}
        </div>
      </div>
    {:else if keepRunner}
      <!-- A search has its own note about the phone, and this stays. -->
      <p id="{uid}-runner" class="mt-6 max-w-prose text-sm">{keepRunner}</p>
    {/if}

    {#if showsSearch}
      <InputGroup.Root class="mt-6 max-w-sm">
        <InputGroup.Addon><Search aria-hidden="true" /></InputGroup.Addon>
        <InputGroup.Input
          bind:ref={searchField}
          bind:value={query}
          type="search"
          placeholder="Search by name"
          aria-label="Search the answers"
          autocomplete="off"
        />
      </InputGroup.Root>
    {/if}
    <!-- Below a long list, nobody finds it. -->
    {#if isLong}{@render unsure()}{/if}

    <!-- A container, so that the cards follow the room that they have, also beside the picture. -->
    <div class="@container mt-6">
      <!-- The region is there before its text, so that a screen reader says the text. -->
      <div aria-live="polite" data-no-answer>
        {#if found}
          <p class="sr-only">
            {#if shown.length > 0}In the list: {formatList(shown.map(({ title }) => title))}.{/if}
            {phoneReason(found.reason)}
            {found.text}
          </p>
        {:else if elsewhere}
          <p class="max-w-prose text-muted-foreground">
            {elsewhere.title} is an answer to a different question: “{elsewhere.question}”
          </p>
        {:else if ending}
          <div class="max-w-prose space-y-2 text-muted-foreground">
            {#each endingText(ending) as line (line)}<p>{line}</p>{/each}
          </div>
        {:else if shown.length === 0}
          <p class="max-w-prose text-muted-foreground">{noAnswerText(id)}</p>
        {/if}
      </div>
      {#if shown.length > 0 && current.several}
        <div
          role="group"
          aria-labelledby="guide-heading"
          aria-describedby={describedBy}
          class="space-y-6"
        >
          {#each groups as group (group)}
            <div>
              {#if group}
                <h2 class="mb-2 text-sm font-medium text-muted-foreground">{group}</h2>
              {/if}
              <div class="grid gap-3 @min-[36rem]:grid-cols-2">
                {#each shown.filter((option) => option.group === group) as option (option.id)}
                  <label
                    for="{uid}-{option.id}"
                    class="relative isolate block cursor-pointer overflow-hidden rounded-lg border-2 p-4 transition-colors hover:bg-accent/50 has-focus-visible:ring-3 has-focus-visible:ring-ring {chosen.includes(
                      option.id
                    )
                      ? 'border-primary bg-accent/30'
                      : 'border-border has-focus-visible:border-ring'}"
                  >
                    <ChoiceWash name={option.id} selected={chosen.includes(option.id)} still />
                    <!-- See ChoiceCard for the color. -->
                    <span
                      class="relative block {chosen.includes(option.id)
                        ? '[--muted-foreground:var(--foreground)]'
                        : ''}"
                    >
                      {@render content(option)}
                    </span>
                    <span class="absolute right-4 top-4">
                      <!-- eslint-disable shadcn/no-restyle -- the card around it has the focus ring -->
                      <Checkbox
                        id="{uid}-{option.id}"
                        class="focus-visible:ring-0"
                        checked={chosen.includes(option.id)}
                        onCheckedChange={(on) => toggle(option, on)}
                      />
                      <!-- eslint-enable shadcn/no-restyle -->
                    </span>
                  </label>
                {/each}
              </div>
            </div>
          {/each}
        </div>
      {:else if shown.length > 0}
        <RadioGroup
          value={chosen[0] ?? ""}
          onValueChange={chooseOne}
          onkeydown={selectFocused}
          aria-labelledby="guide-heading"
          aria-describedby={describedBy}
          class={shown.length >= LONG ? "@min-[36rem]:grid-cols-2" : ""}
        >
          {#each shown as option (option.id)}
            <ChoiceCard value={option.id} id="{uid}-card-{option.id}" stillWash>
              {@render content(option)}
            </ChoiceCard>
          {/each}
        </RadioGroup>
      {/if}
      {#if found ?? shortList}
        <div
          class={["max-w-prose text-sm text-muted-foreground", shown.length > 0 && "mt-4"]}
          data-phone-note
        >
          <PhoneNote {...(found ?? shortList)!} from={id} />
        </div>
      {/if}
    </div>

    {#if forOther}
      <div bind:this={nameField} class="mt-6 max-w-sm scroll-mb-24 space-y-2">
        <Label for="{uid}-name">What is their first name? (optional)</Label>
        <Input
          id="{uid}-name"
          value={editing ? draftName : guide.name}
          oninput={(event) => {
            draftName = event.currentTarget.value;
            if (!editing) guide.call(draftName);
          }}
          maxlength={NAME_LENGTH}
          autocomplete="off"
          aria-describedby="{uid}-name-hint"
        />
        <p id="{uid}-name-hint" class="text-sm text-muted-foreground">
          The steps then say, for example, “On Sam's iPhone”. The name stays in this browser.
        </p>
      </div>
    {/if}

    {#if !isLong}{@render unsure()}{/if}

    <!-- With very large text the buttons need several rows, and would cover the answers. -->
    <div
      class={[
        "-mx-4 mt-8 border-t border-border/40 bg-background px-4 py-3 sm:mx-0 sm:px-0",
        // Over the answers, it would hide "Not now", which must be as easy to select as an app.
        !inPart && "sticky bottom-0 @max-[18rem]:static",
        !isLong && "sm:static sm:border-0 sm:bg-transparent",
      ]}
    >
      <!-- The region is there before its text, so that a screen reader says the text. -->
      <div aria-live="polite">
        {#if unfitting.length > 0}
          <p class="mb-3 max-w-prose text-sm" data-asks-again>
            {misfitNotes(unfitting, helps)
              .map(({ text }) => text)
              .join(" ")}
            {#if editing}
              If you save this answer, the guide asks you to select again.
            {:else}
              If you continue, the guide asks you to select again.
            {/if}
          </p>
        {/if}
        {#if undone.length > 0}
          <p class="mb-3 max-w-prose text-sm">
            This changes parts that you finished:
            {formatList(undone.map((chapter) => chapterTitle(chapter.id)))}. If you change back
            later, they are finished again.
          </p>
        {/if}
      </div>
      {#if asked}
        <div class="flex flex-wrap items-center gap-2">
          <Button size="lg" disabled={chosen.length === 0} onclick={save}>Continue</Button>
          {@render backButton()}
        </div>
      {:else if editing}
        <div class="flex flex-wrap items-center gap-2">
          <Button size="lg" disabled={chosen.length === 0} onclick={save}>Save this answer</Button>
          <Button size="lg" variant="ghost-muted" onclick={keep}>
            {waitsLater ? "Decide later" : answeredBefore ? "Keep my old answer" : "Leave it open"}
          </Button>
        </div>
      {:else}
        <div class="flex flex-wrap items-center gap-2">
          <Button size="lg" disabled={chosen.length === 0} onclick={goOn}>Continue</Button>
          <Button size="lg" variant="ghost-muted" onclick={leaveOpen}>Skip</Button>
          {@render backButton()}
        </div>
      {/if}
    </div>
  </div>

  <aside class="hidden lg:block" aria-label="Your setup">
    <div class="sticky top-28"><SetupPicture /></div>
  </aside>
</div>
