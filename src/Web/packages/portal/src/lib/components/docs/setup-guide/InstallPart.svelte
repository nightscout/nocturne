<script lang="ts">
  import DocsSiteField from "#lib/components/docs/site/DocsSiteField.svelte";
  import InstallSections from "./InstallSections.svelte";
  import { INSTALL_PARTS } from "./installations.svelte.js";
  import type { StepText } from "./types.js";

  interface Props {
    install: NonNullable<StepText["install"]>;
  }

  let { install }: Props = $props();

  // The text of a step is a new object after each change of the plan. Only another guide loads again.
  const id = $derived(install.guide);
  const parts = $derived(INSTALL_PARTS[id]());
</script>

<div class="mt-8">
  <DocsSiteField class="max-w-sm" />
  {#await parts}
    <p class="mt-6 text-muted-foreground" role="status">Loading the steps…</p>
  {:then loaded}
    <InstallSections {...install} {...loaded} />
  {:catch}
    <p class="mt-6" role="alert">
      The steps did not load. Open the installation guide, or load this page again.
    </p>
  {/await}
</div>
