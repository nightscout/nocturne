<script lang="ts">
  import ArrowLeft from "@lucide/svelte/icons/arrow-left";
  import ExternalLink from "@lucide/svelte/icons/external-link";
  import Laptop from "@lucide/svelte/icons/laptop";
  import Printer from "@lucide/svelte/icons/printer";
  import Server from "@lucide/svelte/icons/server";
  import Smartphone from "@lucide/svelte/icons/smartphone";
  import { untrack } from "svelte";
  import { Button } from "@nocturne/ui/ui/button";
  import CodeBlock from "#lib/components/docs/CodeBlock.svelte";
  import Screenshot from "#lib/components/docs/Screenshot.svelte";
  import DocsSiteField from "#lib/components/docs/site/DocsSiteField.svelte";
  import { docsSite } from "#lib/components/docs/site/site.svelte.js";
  import { guide, type StepPlace } from "./guide.svelte.js";
  import GuideHeading from "./GuideHeading.svelte";
  import PathPicture from "./PathPicture.svelte";
  import { deviceLabel } from "./plan.svelte.js";
  import QrCode from "./QrCode.svelte";
  import ReadingPicture from "./ReadingPicture.svelte";
  import { open } from "./screens.js";
  import StuckHelp from "./StuckHelp.svelte";
  import ViewersScreen from "./ViewersScreen.svelte";

  interface Props {
    place: StepPlace;
    stuck: boolean;
  }

  let { place, stuck }: Props = $props();

  const step = $derived(place.step);
  const steps = $derived(place.chapter.steps);
  const DeviceIcon = $derived(
    step.device === "here" ? Laptop : step.device === "server" ? Server : Smartphone
  );
  /** Steps in a row on this device, said once, when the person must fetch it. */
  const run = $derived.by(() => {
    if (place.index > 0 && steps[place.index - 1].device === step.device) return 0;
    const rest = steps.slice(place.index);
    const end = rest.findIndex((other) => other.device !== step.device);
    return end === -1 ? rest.length : end;
  });
  const moved = $derived(place.index > 0 && run > 0);

  const action = $derived(step.action);
  // A page of the person's own site needs its address first.
  const ownPage = $derived(action && "path" in action ? action.path : undefined);
  const needsAddress = $derived(ownPage !== undefined && docsSite.host === null);
  const href = $derived(
    action && "href" in action
      ? action.href
      : ownPage !== undefined && docsSite.host
        ? `https://${docsSite.host}${ownPage}`
        : undefined
  );

  // Read one time: a part of an address can be a valid one, and the field must not go away then.
  const asksAddress = untrack(
    () => step.address === true || ((step.commandHasDomain || ownPage) && docsSite.host === null)
  );

  /** After the main button, "I see this" is the main thing to do. */
  let opened = $state(false);
  const ready = $derived(href === undefined || opened || step.address === true);
  /** The step is about the address, so it cannot be finished without one. */
  const needsDomain = $derived(
    (step.address === true || step.commandHasDomain === true) && docsSite.host === null
  );
  /** A part after the first glucose can wait, also when it is not finished. */
  const canWait = $derived(
    guide.glucoseShows && !place.chapter.optional && !guide.finished(place.chapter)
  );

  function proceed() {
    guide.finish(step);
    const following = steps.slice(place.index + 1).find((other) => !guide.done.includes(other.id));
    const next = guide.next;
    if (following) open({ kind: "step", id: following.id, stuck: false });
    else if (place.chapter.flows && next) {
      open({ kind: "step", id: guide.nextStep(next).id, stuck: false });
    } else if (guide.complete && !place.chapter.glucose) {
      guide.fresh = place.chapter.id;
      open({ kind: "complete" });
    } else {
      guide.fresh = place.chapter.id;
      open({ kind: "done", id: place.chapter.id });
    }
  }

  function leave() {
    guide.setAside(place.chapter);
    open({ kind: "map" });
  }

  function back() {
    if (stuck) open({ kind: "step", id: step.id, stuck: false });
    else if (place.index === 0) open({ kind: "map" });
    else open({ kind: "step", id: steps[place.index - 1].id, stuck: false });
  }
</script>

<div class="mx-auto max-w-2xl py-4 lg:py-10">
  <div class="flex items-center justify-between gap-4 text-sm text-muted-foreground">
    <p class="min-w-0 wrap-anywhere">
      {#if steps.length > 1}
        {place.chapter.title}: step {place.index + 1} of {steps.length}
      {:else}
        {place.chapter.title}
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
    {#if stuck && step.viewers}
      <ViewersScreen {place} app={step.viewers.app} onmoved={proceed} />
    {:else if stuck}
      <p class="mb-2 text-muted-foreground">{step.title}</p>
      <GuideHeading>
        {#if step.stops}
          Where did you stop?
        {:else if needsDomain}
          You can do this step later
        {:else}
          What do you see?
        {/if}
      </GuideHeading>
      <div class="mt-4"><StuckHelp {step} canFinish={!needsDomain} onfixed={proceed} /></div>
    {:else}
      <p class="mb-3 flex items-center gap-2 font-medium">
        <DeviceIcon class="size-5 text-muted-foreground" aria-hidden="true" />
        {deviceLabel(step.device, guide)}
      </p>
      <GuideHeading>{step.title}</GuideHeading>
      <div class="mt-4 max-w-prose space-y-2 text-muted-foreground">
        {#if moved && step.device !== "here" && run > 1}
          <p class="text-foreground">You need this device for the next {run} steps.</p>
        {/if}
        {#each step.body as line (line)}
          <p>{line}</p>
        {/each}
      </div>

      {#if step.asked}
        <h2 class="mt-8 text-sm font-medium">What Nocturne asks, and what to answer</h2>
        <ol class="mt-3 list-none border-t border-border p-0">
          {#each step.asked as { asks, answer } (asks)}
            <li
              class="border-b border-border py-3 last:border-b-0 sm:grid sm:grid-cols-[14rem_minmax(0,1fr)] sm:gap-6"
            >
              <span class="block text-sm text-muted-foreground">{asks}</span>
              <span class="mt-0.5 block wrap-anywhere sm:mt-0">{answer}</span>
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

      {#if asksAddress}
        <DocsSiteField class="mt-6 max-w-sm" />
      {/if}

      {#if step.command && needsDomain}
        <p class="mt-2 text-sm text-muted-foreground">
          Enter your domain first. The text to copy then contains it.
        </p>
      {:else if step.command}
        <CodeBlock code={step.command} copy="labeled" class="mt-6" />
      {/if}

      {#if step.picture?.kind === "path"}
        <div class="mt-6"><PathPicture picture={step.picture} /></div>
      {:else if step.picture?.kind === "screenshot" && !step.picture.result}
        <Screenshot id={step.picture.id} class="my-6" />
      {/if}

      {#if action}
        <div class="mt-6 flex flex-wrap items-start gap-2">
          <Button
            size="cta"
            variant={ready ? "outline" : "default"}
            {href}
            disabled={needsAddress}
            target="_blank"
            rel="external noopener noreferrer"
            onclick={() => (opened = true)}
          >
            {action.label}
            <ExternalLink aria-hidden="true" />
          </Button>
          {#if href && ownPage !== undefined}
            <QrCode url={href} />
          {/if}
        </div>
        {#if needsAddress}
          <p class="mt-2 text-sm text-muted-foreground">
            Enter the address of your site first. The button then opens the correct page.
          </p>
        {/if}
      {/if}

      <section class="mt-8 border-t border-border pt-6" aria-labelledby="step-sees">
        {#if step.viewers}
          <h2 id="step-sees" class="sr-only">Your answer</h2>
        {:else}
          <h2 id="step-sees" class="text-sm font-medium text-muted-foreground">
            When it works, you see
          </h2>
          <p class="mt-1 text-lg">{step.sees}</p>
        {/if}
        {#if step.picture?.kind === "screenshot" && step.picture.result}
          <Screenshot id={step.picture.id} class="my-4" />
        {:else if step.picture?.kind === "reading"}
          <ReadingPicture />
        {/if}
        <div class="mt-5 flex flex-wrap gap-2">
          <Button
            size="cta"
            variant={ready ? "default" : "outline"}
            disabled={needsDomain}
            onclick={proceed}
          >
            {step.viewers ? "Nobody uses it now" : "I see this"}
          </Button>
          <Button
            size="cta"
            variant="ghost-muted"
            onclick={() => open({ kind: "step", id: step.id, stuck: true })}
          >
            {#if step.viewers}
              Someone still uses it
            {:else if needsDomain}
              I do not have it yet
            {:else}
              It does not look like this
            {/if}
          </Button>
        </div>
        {#if needsDomain}
          <p class="mt-2 text-sm text-muted-foreground">
            “I see this” works after you enter the address.
          </p>
        {/if}
      </section>
    {/if}
  </div>

  <div class="mt-10 flex flex-wrap items-center gap-x-4 gap-y-2">
    <Button variant="ghost-muted" onclick={back}>
      <ArrowLeft aria-hidden="true" />
      Back
    </Button>
    {#if canWait && !step.viewers}
      <Button variant="ghost-muted" onclick={leave}>Leave this part for later</Button>
    {/if}
  </div>
</div>
