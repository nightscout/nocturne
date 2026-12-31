<script lang="ts">
  import { invoke } from "@tauri-apps/api/core";
  import { listen } from "@tauri-apps/api/event";
  import { goto } from "$app/navigation";
  import { resolve } from "$app/paths";
  import { onMount } from "svelte";
  import { Card, CardContent } from "@nocturne/ui/ui/card";
  import { Button } from "@nocturne/ui/ui/button";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import Monitor from "@lucide/svelte/icons/monitor";
  import Settings from "@lucide/svelte/icons/settings";
  import GlucoseReadout from "#lib/GlucoseReadout.svelte";
  import type { Reading } from "#lib/glucose-types.js";
  import { preferences } from "#lib/preferences.svelte.js";

  let reading = $state<Reading | null>(null);
  let linked = $state(false);
  let now = $state(Date.now());

  onMount(() => {
    let linkChanges = 0;
    function readLink() {
      invoke<boolean>("companion_is_linked")
        .then((l) => (linked = l))
        .catch(() => {});
    }

    // Seed from the last-written file and the current link state; live values arrive via events.
    invoke<Reading | null>("get_current_glucose")
      .then((r) => {
        if (linkChanges === 0) reading ??= r;
      })
      .catch(() => {});
    readLink();

    // Re-tick so "x min ago" stays current between readings.
    const timer = setInterval(() => (now = Date.now()), 30_000);
    const unReading = listen<Reading | null>("glucose-updated", (event) => {
      // A poll with no current reading (sensor gap) emits null — keep the last value and let it
      // go stale rather than dropping back to the "waiting" card.
      if (event.payload) {
        reading = event.payload;
        now = Date.now();
      }
    });
    const unLinkChanged = listen("companion-link-changed", () => {
      linkChanges += 1;
      reading = null;
      readLink();
    });
    return () => {
      clearInterval(timer);
      unReading.then((fn) => fn());
      unLinkChanged.then((fn) => fn());
    };
  });
</script>

<main class="mx-auto flex min-h-screen max-w-md flex-col gap-6 p-6">
  <header class="flex items-center gap-3">
    <Monitor class="text-primary h-6 w-6" />
    <h1 class="text-lg font-semibold">Nocturne Companion</h1>
    <Button
      variant="ghost"
      size="icon"
      class="ml-auto"
      onclick={() => goto(resolve("/settings"))}
      aria-label="Settings"
    >
      <Settings class="h-4 w-4" />
    </Button>
  </header>

  {#if reading}
    <GlucoseReadout {reading} units={preferences.units} {now} />
  {:else if linked}
    <Card>
      <CardContent class="flex flex-col items-center gap-3 py-8 text-center">
        <Loader2 class="text-primary h-6 w-6 animate-spin" />
        <p class="text-muted-foreground text-sm">Waiting for the first reading…</p>
      </CardContent>
    </Card>
  {:else}
    <Card>
      <CardContent class="flex flex-col items-center gap-3 py-8 text-center">
        <p class="text-sm font-medium">Not connected</p>
        <p class="text-muted-foreground text-sm">
          Connect a data source to start syncing your glucose.
        </p>
        <Button size="sm" onclick={() => goto(resolve("/settings"))}>Open Settings</Button>
      </CardContent>
    </Card>
  {/if}
</main>
