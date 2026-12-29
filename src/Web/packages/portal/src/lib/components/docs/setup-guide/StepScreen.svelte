<script lang="ts">
  import ArrowLeft from "@lucide/svelte/icons/arrow-left";
  import ExternalLink from "@lucide/svelte/icons/external-link";
  import Laptop from "@lucide/svelte/icons/laptop";
  import Server from "@lucide/svelte/icons/server";
  import Smartphone from "@lucide/svelte/icons/smartphone";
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
  import { open } from "./screens.js";
  import StuckHelp from "./StuckHelp.svelte";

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

  /** After the main button, "I see this" is the main thing to do. */
  let opened = $state(false);
  const ready = $derived(href === undefined || opened || step.address === true);

  function proceed() {
    guide.finish(step);
    const following = steps.slice(place.index + 1).find((other) => !guide.done.includes(other.id));
    if (following) open({ kind: "step", id: following.id, stuck: false });
    else {
      guide.fresh = place.chapter.id;
      open({ kind: "done", id: place.chapter.id });
    }
  }

  function back() {
    if (stuck) open({ kind: "step", id: step.id, stuck: false });
    else if (place.index === 0) open({ kind: "map" });
    else open({ kind: "step", id: steps[place.index - 1].id, stuck: false });
  }
</script>

<div class="mx-auto max-w-2xl py-4 lg:py-10">
  <div class="flex items-center justify-between gap-4 text-sm text-muted-foreground">
    <p>{place.chapter.title}: step {place.index + 1} of {steps.length}</p>
    <Button variant="subtle" size="inline" class="min-h-11" onclick={() => open({ kind: "map" })}>
      My plan
    </Button>
  </div>

  <div class="mt-6">
    {#if stuck}
      <p class="mb-2 text-muted-foreground">{step.title}</p>
      <GuideHeading>{step.answers?.no ?? "What do you see?"}</GuideHeading>
      <div class="mt-4"><StuckHelp {step} onfixed={proceed} /></div>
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

      {#if step.address || needsAddress}
        <DocsSiteField class="mt-6 max-w-sm" />
      {/if}

      {#if step.command}
        <CodeBlock code={step.command} class="mt-6" />
      {/if}

      {#if step.picture?.kind === "path"}
        <div class="mt-6"><PathPicture picture={step.picture} /></div>
      {:else if step.picture && !step.picture.result}
        <Screenshot id={step.picture.id} class="my-6" />
      {/if}

      {#if action}
        <div class="mt-6 flex flex-wrap items-start gap-2">
          <Button
            size="cta"
            variant={ready && !(step.address && !docsSite.host) ? "outline" : "default"}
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
        {#if step.answers}
          <h2 id="step-sees" class="sr-only">Your answer</h2>
        {:else}
          <h2 id="step-sees" class="text-sm font-medium text-muted-foreground">
            When it works, you see
          </h2>
          <p class="mt-1 text-lg">{step.sees}</p>
        {/if}
        {#if step.picture?.kind === "screenshot" && step.picture.result}
          <Screenshot id={step.picture.id} class="my-4" />
        {/if}
        <div class="mt-5 flex flex-wrap gap-2">
          <Button size="cta" variant={ready ? "default" : "outline"} onclick={proceed}>
            {step.answers?.yes ?? "I see this"}
          </Button>
          <Button
            size="cta"
            variant="ghost-muted"
            onclick={() => open({ kind: "step", id: step.id, stuck: true })}
          >
            {step.answers?.no ?? "It does not look like this"}
          </Button>
        </div>
      </section>
    {/if}
  </div>

  <div class="mt-10">
    <Button variant="ghost-muted" onclick={back}>
      <ArrowLeft aria-hidden="true" />
      Back
    </Button>
  </div>
</div>
