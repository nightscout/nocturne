<script lang="ts">
  import CodeBlock from "../../CodeBlock.svelte";
  import CopyKeysFile from "../CopyKeysFile.svelte";
  import RouteChoice from "../RouteChoice.svelte";
  import AddTemplate from "./AddTemplate.svelte";
  import FillForm from "./FillForm.svelte";
  import { SUMMARY } from "../classes.js";
  import { requireInstallGuide } from "../guide.svelte.js";
  import stackFile from "#lib/release/portainer/docker-compose.yaml?raw";

  const guide = requireInstallGuide();

  const route = $derived(guide.choice("deploy", "template"));

  const ROUTES = [
    {
      value: "template",
      title: "App template",
      description: "Portainer shows a form. You paste one value into each field.",
      recommended: true,
    },
    {
      value: "editor",
      title: "Stack editor",
      description: "You paste the stack file and the keys file into Portainer.",
    },
  ];
</script>

<p class="text-muted-foreground mb-4">
  There are two procedures. Select one. This page then shows only that procedure.
</p>
<RouteChoice id="deploy" label="How to deploy in Portainer" options={ROUTES} fallback="template" />

{#if route === "template"}
  <h3 data-install-step="1" class="text-xl font-semibold mt-6 mb-3">Add the template URL</h3>
  <AddTemplate />

  <h3 data-install-step="2" class="text-xl font-semibold mt-6 mb-3">Deploy from the template</h3>
  <FillForm />
{:else}
  <ol
    data-install-step="manual"
    class="list-decimal list-inside space-y-3 text-muted-foreground mb-8"
  >
    <li>
      In Portainer, go to <strong class="text-foreground">Stacks &rsaquo; Add stack</strong>. Name
      it <code class="text-xs bg-muted/50 px-1.5 py-0.5 rounded">nocturne</code> and select
      <strong class="text-foreground">Web editor</strong>.
    </li>
    <li>
      Paste the contents of
      <code class="text-xs bg-muted/50 px-1.5 py-0.5 rounded">docker-compose.yaml</code>
      into the editor. The file is below. It is also in the
      <a
        href="https://github.com/nightscout/nocturne/releases/latest"
        class="text-primary hover:underline"
      >
        latest GitHub Release
      </a>.
      <details class="mt-3">
        <summary class={SUMMARY}>Show docker-compose.yaml</summary>
        <CodeBlock code={stackFile} class="mt-2" maxHeight="400px" />
      </details>
    </li>
    <li>
      Scroll to <strong class="text-foreground">Environment variables</strong>. Select
      <strong class="text-foreground">Advanced mode</strong>. Paste the file that you made in Step
      1.
      <div class="mt-3">
        <CopyKeysFile keysStep="keys" />
      </div>
    </li>
    <li>Select <strong class="text-foreground">Deploy the stack</strong>.</li>
  </ol>
{/if}
