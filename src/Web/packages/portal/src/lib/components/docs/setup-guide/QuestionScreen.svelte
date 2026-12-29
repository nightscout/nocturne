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
  import ChoiceCard from "@nocturne/app/components/wizard/ChoiceCard.svelte";
  import { guide } from "./guide.svelte.js";
  import GuideHeading from "./GuideHeading.svelte";
  import NodeTile from "./NodeTile.svelte";
  import PictureStrip from "./PictureStrip.svelte";
  import { question } from "./questions.svelte.js";
  import { open } from "./screens.js";
  import SetupPicture from "./SetupPicture.svelte";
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

  const current = $derived(question(id, guide));
  const chosen = $derived(
    (editing ? draft : (guide.answers[id] ?? [])).filter((answer) =>
      current.options.some((option) => option.id === answer)
    )
  );
  const undone = $derived(editing ? guide.undoneBy(id, chosen) : []);
  const forOther = $derived(
    editing
      ? id === "who" && (chosen.includes("caregiver") || chosen.includes("helper"))
      : id === "who" && !guide.self
  );
  const topic = $derived(guide.topics.indexOf(current.topic) + 1);
  /** How much of this part's bar is full: a follow-up question fills the next piece of it. */
  const share = $derived.by(() => {
    const inPart = QUESTION_IDS.filter((other) => question(other, guide).topic === current.topic);
    return ((inPart.indexOf(id) + 1) / inPart.length) * 100;
  });

  let query = $state("");
  let searching = $state(false);
  let helping = $state(false);
  let searchField = $state<HTMLInputElement | null>(null);
  let nameField = $state<HTMLElement | null>(null);
  let help = $state<HTMLElement | null>(null);

  const showsSearch = $derived(searching || current.options.length >= LONG);
  const term = $derived(query.trim().toLowerCase());
  const shown = $derived(current.options.filter((option) => matches(option, term)));
  const groups = $derived([...new Set(shown.map((option) => option.group))]);
  // Someone who types "Loop" at the first question learns that it comes later.
  const elsewhere = $derived(
    term.length < 2 || shown.length > 0
      ? undefined
      : QUESTION_IDS.filter((other) => other !== id)
          .flatMap((other) => {
            const found = question(other, guide);
            return found.options
              .filter((option) => matches(option, term))
              .map((option) => ({ title: option.title, question: found.title }));
          })
          .at(0)
  );

  function matches(option: Option, text: string): boolean {
    return `${option.title} ${option.description ?? ""} ${option.search ?? ""}`
      .toLowerCase()
      .includes(text);
  }

  function choose(options: string[]) {
    if (editing) draft = options;
    else guide.answer(id, options);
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
    if (next) {
      open({ kind: "question", id: next });
      return;
    }
    guide.reachMap();
    open({ kind: "map" });
  }

  function save() {
    guide.answer(id, chosen);
    if (id === "who") {
      guide.name = draftName;
      guide.save();
    }
    proceed();
  }

  function keep() {
    if (answeredBefore) open({ kind: "map" });
    else leaveOpen();
  }

  function back() {
    const previous = guide.before(id);
    if (previous) open({ kind: "question", id: previous });
    else open({ kind: "front" });
  }

  function leaveOpen() {
    guide.leaveOpen(id);
    proceed();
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
  <span class="flex items-center gap-3 pr-7">
    {#if option.logo || option.icon}
      <span data-tile><NodeTile node={option} /></span>
    {/if}
    <span class="min-w-0">
      <span class="block font-medium text-foreground wrap-anywhere">{option.title}</span>
      {#if option.description}
        <span class="mt-0.5 block text-sm text-muted-foreground">{option.description}</span>
      {/if}
    </span>
  </span>
{/snippet}

<div class="grid grid-cols-1 gap-16 py-4 lg:grid-cols-[minmax(0,1fr)_20rem] lg:gap-20 lg:py-10">
  <div class="min-w-0">
    <div class="flex flex-wrap items-center justify-between gap-x-4 gap-y-3">
      <p class="shrink-0 text-sm text-muted-foreground">
        {#if editing}Change your plan{:else}Part {topic} of {guide.topics.length}{/if}
      </p>
      <div class="lg:hidden"><PictureStrip /></div>
    </div>
    {#if !editing}
      <div class="mt-3 flex gap-1" aria-hidden="true">
        {#each guide.topics as name, index (name)}
          <span class="h-1 flex-1 overflow-hidden rounded-full bg-muted">
            <span
              class="block h-full w-(--share) rounded-full bg-brand"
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

    <div class="mt-6">
      {#if shown.length === 0}
        <p class="max-w-prose text-muted-foreground">
          {#if elsewhere}
            {elsewhere.title} is an answer to a different question: “{elsewhere.question}”
          {:else}
            There is no answer with that name. You can continue without it, and the rest of the
            guide works.
          {/if}
        </p>
      {:else if current.several}
        <div role="group" aria-labelledby="guide-heading" class="space-y-6">
          {#each groups as group (group)}
            <div>
              {#if group}
                <h2 class="mb-2 text-sm font-medium text-muted-foreground">{group}</h2>
              {/if}
              <div class="grid gap-3 sm:grid-cols-2">
                {#each shown.filter((option) => option.group === group) as option (option.id)}
                  <label
                    for="{uid}-{option.id}"
                    class="relative block cursor-pointer rounded-lg border-2 p-4 transition-colors hover:bg-accent/50 {chosen.includes(
                      option.id
                    )
                      ? 'border-primary bg-accent/30'
                      : 'border-border'}"
                  >
                    {@render content(option)}
                    <span class="absolute right-4 top-4">
                      <Checkbox
                        id="{uid}-{option.id}"
                        checked={chosen.includes(option.id)}
                        onCheckedChange={(on) => toggle(option, on)}
                      />
                    </span>
                  </label>
                {/each}
              </div>
            </div>
          {/each}
        </div>
      {:else}
        <RadioGroup
          value={chosen[0] ?? ""}
          onValueChange={chooseOne}
          aria-labelledby="guide-heading"
          class={shown.length >= LONG ? "sm:grid-cols-2" : ""}
        >
          {#each shown as option (option.id)}
            <ChoiceCard value={option.id} id="{uid}-card-{option.id}">
              {@render content(option)}
            </ChoiceCard>
          {/each}
        </RadioGroup>
      {/if}
    </div>

    {#if forOther}
      <div bind:this={nameField} class="mt-6 max-w-sm scroll-mb-24 space-y-2">
        <Label for="{uid}-name">What is their first name? (optional)</Label>
        <Input
          id="{uid}-name"
          value={editing ? draftName : guide.name}
          oninput={(event) => {
            const name = event.currentTarget.value.slice(0, 40);
            draftName = name;
            if (editing) return;
            guide.name = name;
            guide.save();
          }}
          maxlength={40}
          autocomplete="off"
          aria-describedby="{uid}-name-hint"
        />
        <p id="{uid}-name-hint" class="text-sm text-muted-foreground">
          The steps then say, for example, “On Sam's iPhone”. The name stays in this browser.
        </p>
      </div>
    {/if}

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
      {#if !showsSearch}
        <Button variant="subtle" size="inline" class="min-h-11" onclick={startSearch}>
          <Search aria-hidden="true" />
          Search
        </Button>
      {/if}
    </div>
    <div
      id="{uid}-help"
      bind:this={help}
      tabindex="-1"
      class="scroll-mb-28 outline-none sm:scroll-mb-8"
    >
      {#if helping}
        <div class="mt-2 max-w-prose rounded-lg bg-muted/50 p-4">
          <p class="font-medium">That is fine.</p>
          {#each current.help as line (line)}
            <p class="mt-2 text-sm text-muted-foreground">{line}</p>
          {/each}
          {#if !editing}
            <Button class="mt-4" variant="outline" onclick={leaveOpen}>
              Continue without an answer
            </Button>
          {/if}
        </div>
      {/if}
    </div>

    <div
      class="sticky bottom-0 -mx-4 mt-8 border-t border-border/40 bg-background px-4 py-3 sm:static sm:mx-0 sm:border-0 sm:bg-transparent sm:px-0"
    >
      {#if undone.length > 0}
        <p class="mb-3 max-w-prose text-sm" aria-live="polite">
          This changes parts that you finished: {undone.map(({ title }) => title).join(", ")}. If
          you change back later, they are finished again.
        </p>
      {/if}
      {#if editing}
        <div class="flex flex-wrap items-center gap-2">
          <Button size="lg" disabled={chosen.length === 0} onclick={save}>Save this answer</Button>
          <Button size="lg" variant="ghost-muted" onclick={keep}>
            {answeredBefore ? "Keep my old answer" : "Leave it open"}
          </Button>
        </div>
      {:else}
        <div class="flex items-center gap-2">
          <Button size="lg" disabled={chosen.length === 0} onclick={proceed}>Continue</Button>
          <Button size="lg" variant="ghost-muted" onclick={leaveOpen}>Skip</Button>
          <Button size="lg" variant="ghost-muted" class="ml-auto" onclick={back}>
            <ArrowLeft aria-hidden="true" />
            Back
          </Button>
        </div>
      {/if}
    </div>
  </div>

  <aside class="hidden lg:block" aria-label="Your setup">
    <div class="sticky top-28"><SetupPicture /></div>
  </aside>
</div>
