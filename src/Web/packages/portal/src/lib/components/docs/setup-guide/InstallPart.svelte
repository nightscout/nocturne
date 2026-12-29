<script lang="ts">
  import { Button } from "@nocturne/ui/ui/button";
  import DocsSiteField from "#lib/components/docs/site/DocsSiteField.svelte";
  import { docsSite } from "#lib/components/docs/site/site.svelte.js";
  import { guide } from "./guide.svelte.js";
  import InstallSection from "./InstallSection.svelte";
  import { INSTALL_PARTS } from "./installations.svelte.js";
  import { open } from "./open.js";
  import type { StepText } from "./types.js";

  interface Props {
    install: NonNullable<StepText["install"]>;
  }

  let { install }: Props = $props();

  // The text of a step is a new object after each change of the plan. Only another guide loads again.
  const id = $derived(install.guide);
  const parts = $derived(INSTALL_PARTS[id]());
  const domainStep = $derived(
    guide.plan.chapters.flatMap(({ steps }) => steps).find(({ kind }) => kind === "get-domain")
  );

  // The steps before the site have the field on one screen. A domain that a person types elsewhere can add or remove steps.
  function askDomain() {
    if (domainStep) open({ kind: "step", id: domainStep.id, stuck: false });
  }
</script>

<div class="mt-8">
  {#if install.domain === "asks"}<DocsSiteField class="max-w-sm" />{/if}
  {#if install.domain === "needs" && !docsSite.host}
    <p>This step needs your domain, and the guide does not have it yet.</p>
    <Button class="mt-3" variant="outline" onclick={askDomain}>Enter your domain</Button>
  {:else}
    {#await parts}
      <p class="mt-6 text-muted-foreground" role="status">Loading the step…</p>
    {:then { bodies, envTemplate }}
      <InstallSection guide={id} body={bodies[install.section]} {envTemplate} />
    {:catch}
      <p class="mt-6" role="alert">
        The step did not load. Open the installation guide, or load this page again.
      </p>
    {/await}
  {/if}
</div>
