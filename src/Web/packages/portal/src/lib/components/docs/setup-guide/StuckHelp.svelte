<script lang="ts">
  import Check from "@lucide/svelte/icons/check";
  import Copy from "@lucide/svelte/icons/copy";
  import ExternalLink from "@lucide/svelte/icons/external-link";
  import { Button } from "@nocturne/ui/ui/button";
  import { DisclosureSummary } from "@nocturne/ui/ui/disclosure";
  import { copyToClipboard } from "@nocturne/ui/utils";
  import DocsSiteField from "#lib/components/docs/site/DocsSiteField.svelte";
  import { docsSite } from "#lib/components/docs/site/site.svelte.js";
  import { untrack } from "svelte";
  import { guide } from "./guide.svelte.js";
  import { question } from "./questions.svelte.js";
  import { open } from "./screens.js";
  import SiteButton from "./SiteButton.svelte";
  import type { CommunityId, Fix, QuestionId, Step } from "./types.js";

  interface Props {
    step: Step;
    /** False while the step has no address, which it cannot be finished without. */
    canFinish: boolean;
    onfixed: () => void;
  }

  let { step, canFinish, onfixed }: Props = $props();

  const uid = $props.id();
  // Read one time: a part of an address can be a valid one, and the field must not go away then.
  const asksAddress = untrack(
    () =>
      docsSite.host === null &&
      [...step.fixes, ...(step.stops ?? []).flatMap((stop) => stop.fixes)].some((fix) => fix.action)
  );

  // SAMPLE links; the community of each system comes from the compatibility matrix.
  const COMMUNITIES: Record<CommunityId, { name: string; href: string }> = {
    nocturne: { name: "Nocturne Discord", href: "https://discord.gg/sKEhtHeb2z" },
    loop: { name: "Loop documentation", href: "https://loopkit.github.io/loopdocs/" },
    trio: { name: "Trio documentation", href: "https://docs.diy-trio.org/" },
    aaps: { name: "AAPS documentation", href: "https://androidaps.readthedocs.io/" },
  };
  const community = $derived(COMMUNITIES[step.community]);

  const ASKED: [QuestionId, string][] = [
    ["glucose", "Glucose"],
    ["phone", "Phone"],
    ["pump", "Pump"],
    ["runner", "What runs the pump"],
    ["hosting", "Nocturne"],
  ];
  /** The fixes the person opened, so the text does not claim more than they did. */
  let tried = $state<string[]>([]);

  // Built from the answers and never from a field, so it has no name, address or password.
  const setup = $derived(
    ASKED.map(([id, label]) => {
      const titles = question(id, guide)
        .options.filter((option) => guide.has(id, option.id))
        .map((option) => option.title);
      return titles.length > 0 ? `\n- ${label}: ${titles.join(", ")}` : "";
    }).join("")
  );
  const expected = $derived(`\nWhen it works, I see: ${step.sees}`);
  const read = $derived(
    tried.length > 0 ? `\nI already read the help for: ${tried.join(", ")}` : ""
  );
  const text = $derived(
    `I use the Nocturne setup guide and I need help with one step.\n\nStep: ${step.title}${expected}${read}\n\nMy setup:${setup}\n\nWhat I see: `
  );

  let copied = $state<"yes" | "failed">();

  async function copy() {
    copied = (await copyToClipboard(text)) ? "yes" : "failed";
  }

  function toggled(problem: string) {
    if (!tried.includes(problem)) tried.push(problem);
  }
</script>

{#snippet remedy({ fix, action }: Fix)}
  <p class="text-sm text-muted-foreground">{fix}</p>
  {#if action}
    <div class="mt-3">
      <SiteButton label={action.label} path={action.path} variant="outline" field={false} />
    </div>
  {/if}
{/snippet}

<div class="space-y-3">
  <p class="text-muted-foreground">
    {#if !canFinish}
      The step stays open in your plan. Come back when you have the address.
    {:else}
      {step.calm ?? "Take your time. You can stop here and come back later."}
    {/if}
  </p>
  <div class="divide-y divide-border rounded-xl border border-border bg-card">
    <!-- One place is open at a time: the person stopped at only one. -->
    {#each step.stops ?? [] as stop (stop.where)}
      <details name="{uid}-stops" ontoggle={() => toggled(stop.where)}>
        <DisclosureSummary variant="row" class="min-h-12">{stop.where}</DisclosureSummary>
        <dl class="space-y-4 px-3 pb-4 pl-9">
          {#each stop.fixes as fix (fix.problem)}
            <div>
              <dt class="font-medium">{fix.problem}</dt>
              <dd class="mt-1">{@render remedy(fix)}</dd>
            </div>
          {/each}
        </dl>
      </details>
    {/each}
    {#each step.fixes as fix (fix.problem)}
      <details ontoggle={() => toggled(fix.problem)}>
        <DisclosureSummary variant="row" class="min-h-12">{fix.problem}</DisclosureSummary>
        <div class="px-3 pb-4 pl-9">{@render remedy(fix)}</div>
      </details>
    {/each}
  </div>
  {#if asksAddress}
    <div class="max-w-sm py-2">
      <p class="mb-3 text-sm text-muted-foreground">
        If you know the address of your site, enter it. The buttons in this help then work.
      </p>
      <DocsSiteField />
    </div>
  {/if}
  {#if canFinish}
    <Button onclick={onfixed}>It works now</Button>
  {:else}
    <Button onclick={() => open({ kind: "map" })}>Go to my plan</Button>
  {/if}
</div>

<section class="mt-10" aria-labelledby="stuck-people">
  <h2 id="stuck-people" class="text-lg font-semibold">Get help from a person</h2>
  <p class="mt-1 max-w-prose text-sm text-muted-foreground">
    {#if step.community === "nocturne"}
      Copy this text, then paste it in the Discord.
    {:else}
      Copy this text. The {community.name} shows where its volunteers answer questions.
    {/if}
    It has no name, no address and no password. An answer can need some time.
  </p>
  <pre class="mt-3 max-w-prose rounded-lg bg-muted/50 p-4 font-sans text-sm whitespace-pre-wrap">{
    text
  }</pre>
  <div class="mt-3 flex flex-wrap gap-3">
    <Button variant="outline" onclick={copy}>
      {#if copied === "yes"}
        <Check aria-hidden="true" />
        Copied
      {:else}
        <Copy aria-hidden="true" />
        Copy my question
      {/if}
    </Button>
    <Button
      variant="ghost-muted"
      href={community.href}
      target="_blank"
      rel="external noopener noreferrer"
    >
      Open the {community.name}
      <ExternalLink aria-hidden="true" />
    </Button>
  </div>
  <p class="mt-2 text-sm text-muted-foreground" aria-live="polite">
    {#if copied === "failed"}The browser did not copy it. Select the text and copy it yourself.{/if}
  </p>
</section>
