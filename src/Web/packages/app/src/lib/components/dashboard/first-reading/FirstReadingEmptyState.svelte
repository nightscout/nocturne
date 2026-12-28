<script lang="ts">
  import { syncReasonText } from "#lib/connectors/connector-sync-reason.svelte.js";
  import { Card, CardContent } from "#lib/components/ui/card/index.js";
  import { EmptyState } from "#lib/components/shared/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import Plug from "@lucide/svelte/icons/plug";
  import KeyRound from "@lucide/svelte/icons/key-round";
  import Download from "@lucide/svelte/icons/download";
  import ArrowRight from "@lucide/svelte/icons/arrow-right";
  import { DropGroup, DropSurface } from "water-ui";
  import { resolve } from "$app/paths";
  import { ConnectionStatus, type ConnectorStatusDto } from "@nocturne/api-client";

  interface Props {
    /**
     * Connectors that have a configuration but have not yet produced any reading. The caller passes
     * only configured connectors, and only reaches this state when every one of them has imported
     * zero records.
     */
    connectors?: ConnectorStatusDto[];
  }

  let { connectors = [] }: Props = $props();

  const hasConnector = $derived(connectors.length > 0);

  /**
   * A connector has run a sync once it records an attempt or a success. With no records to show,
   * that is the only thing separating "synced, nothing there yet" from "hasn't synced yet": both
   * have the status `Quiet`.
   */
  function hasSynced(connector: ConnectorStatusDto): boolean {
    return Boolean(connector.lastSyncAttempt || connector.lastSuccessfulSync);
  }

  const connectorsPath = resolve("settings/connectors");
  const uploaderTokenPath = `${resolve("settings/connectors")}#api-tokens-section`;
  const migrationPath = resolve("settings/migration");
</script>

<Card data-testid="first-reading-empty-state">
  <EmptyState
    art="sunrise"
    title="Waiting for your first reading"
    headingLevel={2}
    body="Your glucose chart will appear here as soon as the first reading arrives."
  />
  <CardContent class="space-y-4">
    {#if hasConnector}
      <div class="space-y-3" data-testid="waiting-connectors">
        {#each connectors as connector (connector.id ?? connector.name)}
          <div
            class="flex items-start gap-4 rounded-lg border bg-card p-4"
            data-testid="waiting-connector"
          >
            <div
              class="flex h-10 w-10 shrink-0 items-center justify-center rounded-lg bg-primary/10"
            >
              <Loader2 class="h-5 w-5 animate-spin text-primary" />
            </div>
            <div class="min-w-0 flex-1">
              <h4 class="font-medium">
                {#if connector.name}
                  Waiting for the first sync from {connector.name}
                {:else}
                  Waiting for the first sync from your connector
                {/if}
              </h4>
              {#if hasSynced(connector)}
                {#if connector.stateReason || connector.status === ConnectionStatus.Error}
                  <p class="mt-1 text-sm text-muted-foreground" data-testid="connector-outcome">
                    Last sync:
                    {syncReasonText(
                      connector.stateReason,
                      connector.sourceEnd,
                      connector.stateRead
                    )}
                  </p>
                {:else}
                  <p
                    class="mt-1 text-sm text-muted-foreground"
                    data-testid="connector-synced-empty"
                  >
                    It synced, but no readings have come through yet. New data can take a little
                    while to appear.
                  </p>
                {/if}
              {:else}
                <p class="mt-1 text-sm text-muted-foreground" data-testid="connector-not-synced">
                  Its first sync is not done yet. This can take a few minutes.
                </p>
              {/if}
            </div>
          </div>
        {/each}
        <Button variant="outline" href={connectorsPath}>
          <Plug class="h-4 w-4" />
          Manage connectors
          <ArrowRight class="h-4 w-4" />
        </Button>
      </div>
    {:else}
      <p class="text-sm text-muted-foreground" data-testid="no-connector-intro">
        No data source is configured yet. Pick whichever matches how you track your glucose.
      </p>
      <!-- No `fonts`: these sizes are inherited rather than set on the element,
           so there is no class to mirror. The DOM fallback measures it. -->
      <DropGroup name="first reading paths">
        <div class="grid gap-3 @md:grid-cols-3">
          <DropSurface
            as="a"
            name="connector"
            palette="water"
            href={connectorsPath}
            data-testid="path-connector"
            class="group rounded-lg border bg-card transition-colors hover:border-primary/40 hover:bg-muted/40"
            contentClass="flex flex-col gap-2 p-4"
          >
            <Plug data-drop-obstacle class="h-5 w-5 text-primary" />
            <span class="font-medium">Connect a CGM or pump account</span>
            <span class="text-sm text-muted-foreground">
              Pull data automatically from services like Dexcom, LibreLink, or Glooko.
            </span>
          </DropSurface>
          <DropSurface
            as="a"
            name="uploader"
            palette="water"
            href={uploaderTokenPath}
            data-testid="path-uploader"
            class="group rounded-lg border bg-card transition-colors hover:border-primary/40 hover:bg-muted/40"
            contentClass="flex flex-col gap-2 p-4"
          >
            <KeyRound data-drop-obstacle class="h-5 w-5 text-primary" />
            <span class="font-medium">Add an uploader app</span>
            <span class="text-sm text-muted-foreground">
              Create an API token so an app like xDrip, AAPS, Loop, or Trio can send readings.
            </span>
          </DropSurface>
          <DropSurface
            as="a"
            name="migration"
            palette="water"
            href={migrationPath}
            data-testid="path-migration"
            class="group rounded-lg border bg-card transition-colors hover:border-primary/40 hover:bg-muted/40"
            contentClass="flex flex-col gap-2 p-4"
          >
            <Download data-drop-obstacle class="h-5 w-5 text-primary" />
            <span class="font-medium">Coming from Nightscout?</span>
            <span class="text-sm text-muted-foreground">
              Import your existing history from a Nightscout site.
            </span>
          </DropSurface>
        </div>
      </DropGroup>
    {/if}
  </CardContent>
</Card>
