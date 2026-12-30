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
  import type { Chapter, PlanStep } from "./plan.js";
  import { open } from "./open.js";
  import { questionText } from "./question-text.svelte.js";
  import SiteAddress from "./SiteAddress.svelte";
  import SiteButton from "./SiteButton.svelte";
  import { communityOf, stepText } from "./steps.svelte.js";
  import type { Fix } from "./types.js";

  interface Props {
    step: PlanStep;
    chapter: Chapter;
    onfixed: () => void;
  }

  let { step, chapter, onfixed }: Props = $props();

  const uid = $props.id();
  const text = $derived(stepText(step, chapter.id, guide.stepReader));
  const stops = $derived(text.stops ?? []);
  const community = $derived(communityOf(step, text));
  // Read one time: a part of an address can be a valid one, and the field must not go away then.
  const asksAddress = untrack(
    () =>
      !text.site &&
      docsSite.host === null &&
      [...text.fixes, ...stops.flatMap((stop) => stop.fixes)].some(
        (fix) => fix.action && "path" in fix.action
      )
  );

  /** The help that the person opened, so that the text does not claim more than they did. */
  let tried = $state<string[]>([]);
  const question = $derived(questionText(guide, chapter, step, tried));
  let copied = $state<"yes" | "failed">();

  async function copy() {
    copied = (await copyToClipboard(question)) ? "yes" : "failed";
  }

  function toggled(event: Event, what: string) {
    const isOpen = event.currentTarget instanceof HTMLDetailsElement && event.currentTarget.open;
    if (isOpen && !tried.includes(what)) tried.push(what);
  }
</script>

{#snippet remedy({ fix, action }: Fix)}
  <p class="text-sm text-muted-foreground">{fix}</p>
  {#if action && "question" in action}
    <Button
      class="mt-3"
      variant="outline"
      onclick={() => open({ kind: "question", id: action.question })}
    >
      {action.label}
    </Button>
  {:else if action}
    <div class="mt-3">
      <SiteButton label={action.label} path={action.path} variant="outline" field={false} />
    </div>
  {/if}
{/snippet}

<div class="space-y-3">
  <p class="text-muted-foreground">
    {text.calm ?? "Take your time. You can stop here and come back later."}
  </p>
  <div class="divide-y divide-border rounded-xl border border-border bg-card">
    <!-- One place is open at a time: the person stopped at only one. -->
    {#each stops as stop (stop.where)}
      <details name="{uid}-stops" ontoggle={(event) => toggled(event, stop.where)}>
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
    {#each text.fixes as fix (fix.problem)}
      <details ontoggle={(event) => toggled(event, fix.problem)}>
        <DisclosureSummary variant="row" class="min-h-12">{fix.problem}</DisclosureSummary>
        <div class="px-3 pb-4 pl-9">{@render remedy(fix)}</div>
      </details>
    {/each}
  </div>
  {#if text.site}<SiteAddress help />{/if}
  {#if asksAddress}
    <div class="max-w-sm py-2">
      <p class="mb-3 text-sm text-muted-foreground">
        If you know the address of your site, enter it. The buttons in this help then work.
      </p>
      <DocsSiteField />
    </div>
  {/if}
  <Button onclick={onfixed}>It works now</Button>
</div>

<section class="mt-10" aria-labelledby="stuck-people">
  <h2 id="stuck-people" class="text-lg font-semibold">Get help from a person</h2>
  <p class="mt-1 max-w-prose text-sm text-muted-foreground">
    {#if community.ofApp}
      This step is in {community.ofApp}, so the people of {community.name} can help you best. Copy
      this text, and paste it there.
    {:else}
      Copy this text, and paste it in the {community.name}.
    {/if}
    It has no name, no address and no password. The people there are volunteers, so an answer can
    need some time.
  </p>
  <pre
    class="mt-3 max-w-prose rounded-lg bg-muted/50 p-4 font-sans text-sm wrap-anywhere whitespace-pre-wrap"
    >{question}</pre>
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
      Open {community.name}
      <ExternalLink aria-hidden="true" />
    </Button>
  </div>
  <p class="mt-2 text-sm text-muted-foreground" aria-live="polite">
    {#if copied === "yes"}
      Your question is copied. You can paste it now.
    {:else if copied === "failed"}
      The browser did not copy it. Select the text and copy it yourself.
    {/if}
  </p>
</section>
