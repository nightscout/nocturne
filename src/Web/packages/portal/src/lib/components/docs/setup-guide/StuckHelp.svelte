<script lang="ts">
  import Check from "@lucide/svelte/icons/check";
  import Copy from "@lucide/svelte/icons/copy";
  import ExternalLink from "@lucide/svelte/icons/external-link";
  import { Button } from "@nocturne/ui/ui/button";
  import { DisclosureSummary } from "@nocturne/ui/ui/disclosure";
  import { copyToClipboard } from "@nocturne/ui/utils";
  import { guide } from "./guide.svelte.js";
  import { question } from "./questions.svelte.js";
  import type { CommunityId, QuestionId, Step } from "./types.js";

  interface Props {
    step: Step;
    onfixed: () => void;
  }

  let { step, onfixed }: Props = $props();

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
  const expected = $derived(step.answers ? "" : `\nWhen it works, I see: ${step.sees}`);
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
</script>

<div class="space-y-3">
  <p class="text-muted-foreground">
    {step.calm ?? "Take your time. You can stop here and come back later."}
  </p>
  <div class="divide-y divide-border rounded-xl border border-border bg-card">
    {#each step.fixes as { problem, fix } (problem)}
      <details
        ontoggle={() => {
          if (!tried.includes(problem)) tried.push(problem);
        }}
      >
        <DisclosureSummary variant="row" class="min-h-12">{problem}</DisclosureSummary>
        <p class="px-3 pb-4 pl-9 text-sm text-muted-foreground">{fix}</p>
      </details>
    {/each}
  </div>
  <Button onclick={onfixed}>{step.answers?.yes ?? "It works now"}</Button>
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
