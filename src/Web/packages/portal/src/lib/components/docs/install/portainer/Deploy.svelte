<script lang="ts">
  import CodeBlock from "../../CodeBlock.svelte";
  import CopyKeysFile from "../CopyKeysFile.svelte";
  import KeyFields from "../KeyFields.svelte";
  import RouteChoice from "../RouteChoice.svelte";
  import { SUMMARY } from "../classes.js";
  import { requireInstallGuide } from "../guide.svelte.js";
  import stackFile from "#lib/release/portainer/docker-compose.yaml?raw";

  const guide = requireInstallGuide();
  /** Analytics counts the steps of the page only. */
  const marker = (step: string) => (guide.inSetupGuide ? undefined : step);

  const templateUrl =
    "https://raw.githubusercontent.com/nightscout/nocturne/main/deploy/portainer/templates.json";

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

  // The labels of the template's form, as Portainer shows them.
  const TEMPLATE_FIELDS = [
    { label: "Base domain", name: "BASE_DOMAIN" },
    { label: "Instance key", name: "INSTANCE_KEY" },
    { label: "Data protection key", name: "DATA_PROTECTION_KEY" },
    { label: "PostgreSQL bootstrap password", name: "POSTGRES_PASSWORD" },
    { label: "Migrator role password", name: "POSTGRES_MIGRATOR_PASSWORD" },
    { label: "App role password", name: "POSTGRES_APP_PASSWORD" },
    { label: "Web role password", name: "POSTGRES_WEB_PASSWORD" },
  ];
</script>

<p class="text-muted-foreground mb-4">
  There are two procedures. Select one. This page then shows only that procedure.
</p>
<RouteChoice id="deploy" label="How to deploy in Portainer" options={ROUTES} fallback="template" />

{#if route === "template"}
  <h3 data-install-step={marker("1")} class="text-xl font-semibold mt-6 mb-3">
    Add the template URL
  </h3>
  <p class="text-muted-foreground mb-4">
    In Portainer, go to
    <strong class="text-foreground">Settings &rsaquo; App Templates</strong> and set the URL to:
  </p>
  <CodeBlock code={templateUrl} class="mb-4" />
  <p class="text-muted-foreground mb-8">
    Select <strong class="text-foreground">Save settings</strong>.
  </p>

  <h3 data-install-step={marker("2")} class="text-xl font-semibold mt-6 mb-3">
    Deploy from the template
  </h3>
  <ol class="list-decimal list-inside space-y-3 text-muted-foreground mb-8">
    <li>Navigate to <strong class="text-foreground">App Templates</strong> in the sidebar.</li>
    <li>Find <strong class="text-foreground">Nocturne</strong> in the list and select it.</li>
    <li>
      Fill in the configuration form. Copy each value below into the field with the same name.
      <KeyFields fields={TEMPLATE_FIELDS} keysStep="keys" />
    </li>
    <li>
      Leave the other fields as they are. The form has no fields for Discord, Telegram, Slack or
      WhatsApp. You can configure them later.
    </li>
    <li>Select <strong class="text-foreground">Deploy the stack</strong>.</li>
  </ol>
{:else}
  <ol
    data-install-step={marker("manual")}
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
