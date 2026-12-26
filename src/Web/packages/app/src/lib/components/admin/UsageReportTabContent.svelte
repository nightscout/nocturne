<script lang="ts">
  import { resolve } from "$app/paths";
  import * as Tabs from "#lib/components/ui/tabs/index.js";
  import {
    Card,
    CardContent,
    CardDescription,
    CardHeader,
    CardTitle,
  } from "#lib/components/ui/card/index.js";
  import * as Alert from "#lib/components/ui/alert/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import { Switch } from "#lib/components/ui/switch/index.js";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import TriangleAlert from "@lucide/svelte/icons/triangle-alert";
  import type { UsageReportStatus } from "#lib/api/index.js";
  import { remoteErrorMessage } from "#lib/api/remote-error.js";
  import { formatMediumDateTime } from "#lib/utils/formatting.js";

  interface Props {
    status: UsageReportStatus | null;
    loading: boolean;
    error: string | null;
    onSetOptOut: (optedOut: boolean) => Promise<void>;
    onRetry: () => void;
  }

  let { status, loading, error, onSetOptOut, onRetry }: Props = $props();

  let saving = $state(false);
  let saveError = $state<string | null>(null);

  async function setOptOut(optedOut: boolean) {
    saving = true;
    saveError = null;
    try {
      await onSetOptOut(optedOut);
    } catch (err) {
      saveError = remoteErrorMessage(err, "Could not save the setting. Try again.");
    } finally {
      saving = false;
    }
  }
</script>

<Tabs.Content value="usage-report">
  <Card>
    <CardHeader>
      <CardTitle>Usage report</CardTitle>
      <CardDescription>
        Once a day, this server sends a small report to the Nocturne project. The report has no
        health data, no names, and no email addresses.
      </CardDescription>
    </CardHeader>
    <CardContent class="space-y-6">
      {#if status}
        <div class="flex items-start justify-between gap-4">
          <div class="min-w-0 space-y-0.5">
            <Label for="usage-tracking-opt-out">Opt out of usage tracking</Label>
            <p class="text-sm text-muted-foreground">
              When you opt out, the report leaves out the install type, the connectors, the uploader
              apps, and the page views. The server also stops the count of page views, unless its
              settings file turns the count on.
            </p>
          </div>
          <Switch
            id="usage-tracking-opt-out"
            bind:checked={
              () => status?.optedOut ?? false, (checked: boolean) => void setOptOut(checked)
            }
            disabled={saving}
          />
        </div>
        {#if saveError}
          <Alert.Root variant="destructive">
            <TriangleAlert class="h-4 w-4" />
            <Alert.Description>{saveError}</Alert.Description>
          </Alert.Root>
        {/if}

        <div class="space-y-2 text-sm text-muted-foreground">
          <p>
            The server always sends a random ID, its version, and its number of active sites.
            Servers with more than 20 active sites also send their domain, so that the project can
            contact the people who run large servers.
          </p>
          <p>
            The
            <a href={resolve("privacy")} class="underline hover:text-foreground">privacy policy</a>
            lists everything in the report.
          </p>
        </div>

        <div class="space-y-2">
          <h3 class="text-sm font-medium">Last report</h3>
          {#if status.lastReport && status.lastSentAt}
            <p class="text-sm text-muted-foreground">
              Sent {formatMediumDateTime(status.lastSentAt)}. This is the exact text:
            </p>
            <!-- A long report scrolls, and only a focused region scrolls from the keyboard. -->
            <!-- svelte-ignore a11y_no_noninteractive_tabindex -->
            <pre
              class="max-h-96 overflow-auto rounded-md bg-muted p-3 text-xs"
              tabindex="0"
              role="region"
              aria-label="Last report"
              >{status.lastReport}</pre>
          {:else}
            <p class="text-sm text-muted-foreground">This server did not send a report yet.</p>
          {/if}
        </div>
      {:else if loading}
        <div class="flex items-center justify-center py-8">
          <Loader2 class="h-6 w-6 animate-spin text-muted-foreground" />
        </div>
      {:else if error}
        <Alert.Root variant="destructive">
          <TriangleAlert class="h-4 w-4" />
          <Alert.Description>{error}</Alert.Description>
        </Alert.Root>
        <Button variant="outline" onclick={onRetry}>Retry</Button>
      {/if}
    </CardContent>
  </Card>
</Tabs.Content>
