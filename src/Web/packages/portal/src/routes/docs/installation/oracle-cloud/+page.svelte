<script lang="ts">
  import NextSteps from "#lib/components/docs/NextSteps.svelte";
  import SupportNocturne from "#lib/components/docs/SupportNocturne.svelte";
  import Afterwards from "#lib/components/docs/install/oracle-cloud/Afterwards.svelte";
  import InstallSteps from "#lib/components/docs/install/InstallSteps.svelte";
  import { guideSteps } from "#lib/components/docs/install/install-guides.svelte.js";
  import { bodies } from "#lib/components/docs/install/oracle-cloud/bodies.js";
  import InstallGuideBar from "#lib/components/docs/install/InstallGuideBar.svelte";
  import { resolve } from "$app/paths";
  import { createInstallGuide } from "#lib/components/docs/install/guide.svelte.js";

  createInstallGuide({ id: "oracle-cloud" });
</script>

<div class="max-w-3xl">
  <h1 class="text-4xl font-bold tracking-tight mb-4">Oracle Cloud</h1>
  <p class="text-lg text-muted-foreground mb-8">
    Run Nocturne on Oracle Cloud's Always Free tier. One command in the browser sets up the server,
    the network, HTTPS and Nocturne itself. No SSH or Docker knowledge needed.
  </p>
  <p class="text-muted-foreground mb-8">
    On the server, it runs the same
    <a href={resolve("/docs/installation/install-script")} class="text-primary hover:underline">
      install script
    </a>
    as any other Linux server. If you have a server, use that guide.
  </p>

  <InstallSteps id="oracle-cloud" {bodies} place="above-bar" />

  <InstallGuideBar steps={guideSteps("oracle-cloud")} />

  <InstallSteps id="oracle-cloud" {bodies} place="below-bar" />

  <h2 class="text-2xl font-bold mt-8 mb-4">Afterwards</h2>
  <Afterwards />

  <h2 data-install-step="next-steps" class="text-2xl font-bold mt-8 mb-4">Next steps</h2>
  <NextSteps />

  <SupportNocturne />
</div>
