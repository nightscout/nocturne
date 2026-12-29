<script lang="ts">
  import { resolve } from "$app/paths";
  import NextSteps from "#lib/components/docs/NextSteps.svelte";
  import SupportNocturne from "#lib/components/docs/SupportNocturne.svelte";
  import CodeBlock from "#lib/components/docs/CodeBlock.svelte";
  import InstallSteps from "#lib/components/docs/install/InstallSteps.svelte";
  import { guideSteps } from "#lib/components/docs/install/install-guides.svelte.js";
  import { bodies } from "#lib/components/docs/install/portainer/bodies.js";
  import { CODE, SUMMARY } from "#lib/components/docs/install/classes.js";
  import InstallGuideBar from "#lib/components/docs/install/InstallGuideBar.svelte";
  import { createInstallGuide } from "#lib/components/docs/install/guide.svelte.js";
  import { RESET_KEY_RING_SQL } from "#lib/components/docs/install/key-ring-reset.js";
  import envExample from "#lib/release/portainer/default.env.example?raw";

  const guide = createInstallGuide({ id: "portainer", envTemplate: envExample });

  // @wc-ignore
  const resetKeyRingSql = `psql -U nocturne -d nocturne -c '${RESET_KEY_RING_SQL}'`;
</script>

<div class="max-w-3xl">
  <div class="flex items-center gap-4 mb-4">
    <img
      src="/logos/portainer.jpg"
      alt="Portainer"
      class="w-12 h-12 rounded-lg object-cover shrink-0"
    />
    <h1 class="text-4xl font-bold tracking-tight">Portainer</h1>
  </div>
  <p class="text-lg text-muted-foreground mb-8">
    Deploy Nocturne using the Portainer web interface. No command-line access required.
  </p>

  <InstallSteps id="portainer" {bodies} place="above-bar" />

  <InstallGuideBar steps={guideSteps("portainer")} />

  <InstallSteps id="portainer" {bodies} place="below-bar" />

  <h2 data-install-step="next-steps" class="text-2xl font-bold mt-12 mb-4">Next steps</h2>
  <NextSteps />

  <h2 class="text-2xl font-bold mt-12 mb-4">After the installation</h2>
  <details class="mb-3">
    <summary class={SUMMARY}>Update Nocturne</summary>
    <p class="text-muted-foreground mt-2 mb-4">
      Watchtower is included and checks for image updates daily, except for Caddy and Postgres. To
      update everything, including Caddy and Postgres, in Portainer:
    </p>
    <ol class="list-decimal list-inside space-y-2 text-muted-foreground mb-4">
      <li>Navigate to your <strong class="text-foreground">nocturne</strong> stack</li>
      <li>Select <strong class="text-foreground">Editor</strong></li>
      <li>Select <strong class="text-foreground">Update the stack</strong></li>
      <li>Check <strong class="text-foreground">Re-pull image and redeploy</strong></li>
      <li>Select <strong class="text-foreground">Update</strong></li>
    </ol>
  </details>
  <details class="mb-3">
    <summary class={SUMMARY}>Add DATA_PROTECTION_KEY to an existing installation</summary>
    <p class="text-muted-foreground mt-2 mb-4">
      Nocturne encrypts the keys that protect authenticator app secrets, sign-in provider (OIDC)
      client secrets and its server signing key with
      <code class="text-xs bg-muted/50 px-1 py-0.5 rounded">DATA_PROTECTION_KEY</code>. If your
      stack does not have this variable, these keys are not encrypted in the database. Nocturne then
      writes a warning to the log, and each platform administrator gets a notification.
    </p>
    <ol class="list-decimal list-inside space-y-2 text-muted-foreground mb-4">
      <li>
        Copy the <code class="text-xs bg-muted/50 px-1 py-0.5 rounded">DATA_PROTECTION_KEY</code>
        value from the file in Step 1. Do not change the other variables of your stack.
      </li>
      <li>
        In your <strong class="text-foreground">nocturne</strong> stack, add the variable
        <code class="text-xs bg-muted/50 px-1 py-0.5 rounded">DATA_PROTECTION_KEY</code> with that
        value.
      </li>
      <li>
        If you used the stack editor, paste the
        <code class="text-xs bg-muted/50 px-1 py-0.5 rounded">docker-compose.yaml</code>
        of this release into the editor.
      </li>
      <li>Update the stack.</li>
    </ol>
    <p class="text-muted-foreground mb-4">
      When Nocturne starts, it encrypts the stored keys. Data that these keys protect stays
      readable. Keep a copy of the value in a different location from your database backups. If you
      lose it, see "If you lose DATA_PROTECTION_KEY".
    </p>
  </details>
  <details class="mb-3">
    <summary class={SUMMARY}>If you lose DATA_PROTECTION_KEY</summary>
    <p class="text-muted-foreground mt-2 mb-4">
      Nocturne does not start until you set the original value of
      <code class={CODE}>DATA_PROTECTION_KEY</code> again. You cannot recover it from the database.
      If you cannot find the original value, you can delete the encrypted keys as a last resort:
    </p>
    <ol class="list-decimal list-inside space-y-2 text-muted-foreground mb-4">
      <li>
        In Portainer, open <strong class="text-foreground">Containers</strong>. Stop the container
        of the <code class={CODE}>nocturne-api</code> service. Do not stop the stack: the next step
        needs the PostgreSQL container.
      </li>
      <li>
        Open the console of the container of the
        <code class={CODE}>nocturne-postgres-server</code> service, and run this command. It deletes
        the encrypted keys and the data that only they can read.
        <code class={CODE}>psql</code> needs a password: type the value of
        <code class={CODE}>POSTGRES_PASSWORD</code> from the variables of your stack. If you changed
        <code class={CODE}>POSTGRES_USERNAME</code>, use that name in place of
        <code class={CODE}>nocturne</code> after <code class={CODE}>-U</code>.
        <CodeBlock code={resetKeyRingSql} class="mt-2" />
      </li>
      <li>
        In your <strong class="text-foreground">nocturne</strong> stack, put a new value in
        <code class={CODE}>DATA_PROTECTION_KEY</code>. Use a value from
        <code class={CODE}>openssl rand -hex 32</code>. Then update the stack. This starts the API
        again.
      </li>
    </ol>
    <p class="text-muted-foreground mb-2">
      Nocturne makes new keys and encrypts them with the new value. This loses:
    </p>
    <ul class="list-disc list-inside space-y-2 text-muted-foreground mb-4">
      <li>
        Authenticator app setups. Each person who used an authenticator app signs in without a code
        until they set it up again. Trusted devices are removed.
      </li>
      <li>
        The client secrets of sign-in providers (OIDC) that Nocturne stores. The providers stay on,
        but nobody can sign in with such a provider until its client secret is entered again. The
        sign-in page does not show it. If no administrator can sign in another way, your site is in
        recovery mode. A platform administrator who can still sign in, for example with a passkey,
        enters each secret again. In Nocturne, go to Settings, Administration, Identity providers.
        The list shows which providers need their secret. If no platform administrator can sign in,
        use the instance key. The steps are in "Sign in again after a key reset" in the
        <a
          href="{resolve('/scalar')}#nocturne/tag/guide-operator-usage"
          class="text-primary hover:underline"
        >
          operator guide
        </a>. Providers that you set in the configuration are not changed.
      </li>
      <li>
        The identity of this server to other servers that link to it. Nocturne makes a new identity,
        and each of those servers must approve it again.
      </li>
      <li>Guest-link sessions. Each guest needs a new guest link.</li>
    </ul>
    <p class="text-muted-foreground mb-4">
      Your glucose data, treatments and settings stay in the database.
    </p>
  </details>
  <details class="mb-3">
    <summary class={SUMMARY}>Restarts and logs</summary>
    <p class="text-muted-foreground mt-2 mb-4">
      The stack uses the same restart policy and log rotation as the
      <a href={resolve("/docs/installation/docker-compose")} class="text-primary hover:underline">
        Docker Compose bundle
      </a>. Portainer stacks do not read override files. To keep your own logging driver, edit the
      <code class="text-xs bg-muted/50 px-1.5 py-0.5 rounded">logging</code>
      section of each service in the stack editor instead.
    </p>
  </details>
  <details class="mb-3">
    <summary class={SUMMARY}>Connectors</summary>
    <p class="text-muted-foreground mt-2 mb-4">
      Data source connectors (Dexcom, LibreLinkUp, Glooko, and others) are configured through the
      Nocturne UI after deployment. No compose changes are required.
    </p>
  </details>
  <details class="mb-3">
    <summary class={SUMMARY}>Move Nocturne to another server</summary>
    <p class="text-muted-foreground mt-2 mb-4">
      <a href={resolve("/docs/installation/move-server")} class="text-primary hover:underline">
        Move to another server
      </a>
      moves Nocturne to new hardware with all of its data. Select Portainer as your setup.
    </p>
  </details>
  <details class="mb-8">
    <summary class={SUMMARY}>PostgreSQL host-directory storage</summary>
    <p class="text-muted-foreground mt-2 mb-4">
      Portainer's stack editor and app template use the default named Docker volume. Portainer does
      not apply Compose override files. To put PostgreSQL data in a host directory, deploy the
      Docker Compose bundle from the command line with both
      <code class="text-xs bg-muted/50 px-1 py-0.5 rounded">docker-compose.yaml</code>
      and
      <code class="text-xs bg-muted/50 px-1 py-0.5 rounded">docker-compose.bind-data.yaml</code>.
      See the
      <a href={resolve("/docs/installation/docker-compose")} class="text-primary hover:underline">
        Docker Compose guide
      </a>
      for setup and existing-database migration precautions.
    </p>
  </details>

  <SupportNocturne />
</div>
