<script lang="ts">
  import ArrowLeft from "@lucide/svelte/icons/arrow-left";
  import Search from "@lucide/svelte/icons/search";
  import { tick } from "svelte";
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

  const current = $derived(question(id, guide));
  const chosen = $derived(
    (guide.answers[id] ?? []).filter((answer) =>
      current.options.some((option) => option.id === answer)
    )
  );
  const topic = $derived(guide.topics.indexOf(current.topic) + 1);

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

  function toggle(option: Option, on: boolean) {
    if (!on) {
      guide.answer(
        id,
        chosen.filter((answer) => answer !== option.id)
      );
      return;
    }
    const kept = option.alone
      ? []
      : chosen.filter((answer) => !current.options.find(({ id }) => id === answer)?.alone);
    guide.answer(id, [...kept, option.id]);
  }

  /** The name field opens below the answers, where the buttons of a phone can cover it. */
  async function choose(value: string) {
    guide.answer(id, [value]);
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

  function back() {
    const previous = guide.mapped ? null : guide.before(id);
    if (guide.mapped) open({ kind: "map" });
    else if (previous) open({ kind: "question", id: previous });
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
    if (helping) help?.focus();
  }
</script>

{#snippet content(option: Option)}
  <span class="flex items-center gap-3 pr-7">
    {#if option.logo || option.icon}
      <NodeTile node={option} />
    {/if}
    <span class="min-w-0">
      <span class="block font-medium text-foreground wrap-anywhere">{option.title}</span>
      {#if option.description}
        <span class="mt-0.5 block text-sm text-muted-foreground">{option.description}</span>
      {/if}
    </span>
  </span>
{/snippet}

<div class="grid gap-16 py-4 lg:grid-cols-[minmax(0,1fr)_20rem] lg:gap-20 lg:py-10">
  <div class="min-w-0">
    <div class="flex items-center justify-between gap-4">
      <p class="shrink-0 text-sm text-muted-foreground">
        Question {topic} of {guide.topics.length}
      </p>
      <div class="lg:hidden"><PictureStrip /></div>
    </div>
    <div class="mt-3 flex gap-1" aria-hidden="true">
      {#each guide.topics as name, index (name)}
        <span class="h-1 flex-1 rounded-full {index < topic ? 'bg-brand' : 'bg-muted'}"></span>
      {/each}
    </div>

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
          onValueChange={choose}
          aria-labelledby="guide-heading"
          class={shown.length >= LONG ? "sm:grid-cols-2" : ""}
        >
          {#each shown as option (option.id)}
            <ChoiceCard value={option.id}>{@render content(option)}</ChoiceCard>
          {/each}
        </RadioGroup>
      {/if}
    </div>

    {#if id === "who" && !guide.self}
      <div bind:this={nameField} class="mt-6 max-w-sm scroll-mb-24 space-y-2">
        <Label for="{uid}-name">What is their first name? (optional)</Label>
        <Input
          id="{uid}-name"
          value={guide.name}
          oninput={(event) => {
            guide.name = event.currentTarget.value.slice(0, 40);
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
    <div id="{uid}-help" bind:this={help} tabindex="-1" class="outline-none">
      {#if helping}
        <div class="mt-2 max-w-prose rounded-lg bg-muted/50 p-4">
          <p class="font-medium">That is fine.</p>
          {#each current.help as line (line)}
            <p class="mt-2 text-sm text-muted-foreground">{line}</p>
          {/each}
          <Button class="mt-4" variant="outline" onclick={leaveOpen}>
            Continue without an answer
          </Button>
        </div>
      {/if}
    </div>

    <div
      class="sticky bottom-0 -mx-4 mt-8 border-t border-border/40 bg-background px-4 py-3 sm:static sm:mx-0 sm:border-0 sm:bg-transparent sm:px-0"
    >
      <div class="flex items-center gap-2">
        <Button size="lg" disabled={chosen.length === 0} onclick={proceed}>Continue</Button>
        <Button size="lg" variant="ghost-muted" onclick={leaveOpen}>Skip</Button>
        <Button size="lg" variant="ghost-muted" class="ml-auto" onclick={back}>
          <ArrowLeft aria-hidden="true" />
          Back
        </Button>
      </div>
    </div>
  </div>

  <aside class="hidden lg:block" aria-label="Your setup">
    <div class="sticky top-28"><SetupPicture /></div>
  </aside>
</div>
