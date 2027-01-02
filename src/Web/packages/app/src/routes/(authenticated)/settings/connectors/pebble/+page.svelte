<script lang="ts">
  import { page } from "$app/state";
  import { resolve } from "$app/paths";
  import ArrowLeft from "@lucide/svelte/icons/arrow-left";
  import Watch from "@lucide/svelte/icons/watch";
  import { getGoogleHealth } from "#lib/api/generated/googleHealths.generated.remote.js";
  import { canChangeTenantSettings } from "#lib/authorization/tenant-settings.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import * as Card from "#lib/components/ui/card/index.js";
  import { docsUrl } from "#lib/docs-url.js";

  const canConnect = $derived(
    canChangeTenantSettings(page.data.effectivePermissions, page.data.refusedAsDemoSubject)
  );
  const googleHealth = $derived(canConnect ? getGoogleHealth() : null);
  const notEnabled = $derived(googleHealth?.current?.available === false);
</script>

<svelte:head>
  <title>Pebble · Connectors & apps</title>
</svelte:head>

<section class="mx-auto max-w-3xl space-y-6 p-6">
  <a
    class="inline-flex items-center gap-2 text-sm text-muted-foreground"
    href={resolve("settings/connectors")}
  >
    <ArrowLeft class="h-4 w-4" aria-hidden="true" />Connectors & apps
  </a>

  <header class="flex items-center gap-3">
    <div class="rounded-lg bg-primary/10 p-3">
      <Watch class="h-6 w-6" aria-hidden="true" />
    </div>
    <div>
      <h1 class="text-3xl font-semibold">Pebble</h1>
      <p class="text-muted-foreground">
        Steps, heart rate and sleep from the watch, without the Nocturne watchface
      </p>
    </div>
  </header>

  <p class="text-sm text-muted-foreground">
    The Pebble app keeps its data on your phone, so Nocturne cannot fetch it from Pebble. The Pebble
    app can give the data to the health store of your phone. Another app then sends it to Nocturne.
  </p>

  <Card.Root>
    <Card.Header>
      <Card.Title>1. Turn on the sync in the Pebble app</Card.Title>
    </Card.Header>
    <Card.Content class="space-y-2">
      <p>In the Pebble app, open Settings, then Phone, then Health.</p>
      <ul class="list-disc space-y-1 pl-5">
        <li>Turn on "Enable Health Tracking". The app shows the next setting only then.</li>
        <li>On an Android phone, turn on "Sync to Health Connect".</li>
        <li>On an iPhone, turn on "Sync to Apple Health".</li>
      </ul>
      <p>
        When the phone shows the permissions, allow all of them. If one is missing, the Pebble app
        turns the sync off.
      </p>
      <p class="text-muted-foreground">
        A Pebble without a heart rate sensor sends steps and sleep only.
      </p>
    </Card.Content>
  </Card.Root>

  <Card.Root>
    <Card.Header>
      <Card.Title>2. Connect Google Health</Card.Title>
      <Card.Description>Android phone or iPhone: steps, heart rate and sleep</Card.Description>
    </Card.Header>
    <Card.Content class="space-y-3">
      {#if notEnabled}
        <p role="status" class="rounded-lg border p-4">
          Your Nocturne operator did not enable Google Health on this server. On an Android phone,
          you can use Prelude. On an iPhone, there is no other way yet.
        </p>
      {:else}
        <ol class="list-decimal space-y-2 pl-5">
          <li>
            Install the Google Health app on the same phone, and sign in with the Google account of
            an adult.
          </li>
          <li>
            In its connections, connect Health Connect on an Android phone, or Apple Health on an
            iPhone. Allow steps, heart rate and sleep.
          </li>
          <li>Connect the same Google account to Nocturne, select the data, and save.</li>
        </ol>
        {#if canConnect}
          <Button href={resolve("settings/connectors/google-health")}>Open Google Health</Button>
        {:else}
          <p>A person who can change the settings of this site must connect Google Health.</p>
        {/if}
      {/if}
      <p class="text-muted-foreground">
        Nocturne cannot read Apple Health itself. On an iPhone, the data always goes through Google
        Health.
      </p>
    </Card.Content>
  </Card.Root>

  <Card.Root>
    <Card.Header>
      <Card.Title>Or use Prelude</Card.Title>
      <Card.Description>Android phone only: steps and heart rate, without sleep</Card.Description>
    </Card.Header>
    <Card.Content class="space-y-2">
      <p>
        If Prelude is connected to this site, you do not need Google Health. In Prelude, open the
        settings of the connection to Nocturne. Under Health Connect, turn on steps and heart rate.
      </p>
    </Card.Content>
  </Card.Root>

  <div class="space-y-2 text-sm text-muted-foreground">
    <p>
      If the same steps or heart rate arrive in more than one way, each day shows one source only.
      The steps do not count two times.
    </p>
    <p>
      Steps and heart rate that come through Google Health have the source Google Health in
      Nocturne. Google does not tell Nocturne that they are from a Pebble.
    </p>
    <!-- eslint-disable svelte/no-navigation-without-resolve -- an absolute URL to the docs site, not an app route -->
    <a
      class="inline-block underline"
      href={docsUrl("/docs/pebble", "pebble-connection")}
      target="_blank"
      rel="noreferrer"
    >
      Pebble documentation
    </a>
    <!-- eslint-enable svelte/no-navigation-without-resolve -->
  </div>
</section>
