<script lang="ts">
  import type { ConnectorUnreadRecordsDto } from "@nocturne/api-client";
  import TriangleAlert from "@lucide/svelte/icons/triangle-alert";
  import { toast } from "svelte-sonner";
  import { dismissUnread } from "#lib/api/generated/connectorStatus.generated.remote.js";
  import { SkippedRecordsNote } from "#lib/components/shared/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import ConnectionTime from "./ConnectionTime.svelte";

  interface Props {
    connectorId: string;
    unread: ConnectorUnreadRecordsDto;
    /** Whether the viewer may change connectors, which dismissing the note for everyone takes. */
    canDismiss: boolean;
  }

  const { connectorId, unread, canDismiss }: Props = $props();

  let dismissing = $state(false);

  async function dismiss() {
    if (!unread.through) return;
    dismissing = true;
    try {
      await dismissUnread({ connectorId, request: { through: unread.through } });
    } catch (err) {
      toast.error(describeSubmitError(err, "Could not dismiss the note. Try again."));
    } finally {
      dismissing = false;
    }
  }
</script>

<div
  class="rounded-lg border border-warning/30 bg-warning/10 p-4 space-y-2"
  data-testid="unread-records"
>
  <div class="flex items-center gap-2 text-warning">
    <TriangleAlert class="h-5 w-5 shrink-0" aria-hidden="true" />
    <span class="font-medium">Nocturne could not read all data</span>
  </div>
  <SkippedRecordsNote
    unreadable={unread.records}
    dosesUnreadable={unread.doses}
    unreadableBasalPrograms={unread.basalPrograms}
    class="text-sm text-muted-foreground"
  />
  {#if unread.newestDoseAt}
    <p class="text-sm text-muted-foreground">
      <ConnectionTime label="Newest dose left out" at={unread.newestDoseAt} />
    </p>
  {/if}
  <p class="text-sm text-muted-foreground">This note goes away when a later sync reads the data.</p>
  {#if canDismiss}
    <p class="text-sm text-muted-foreground">
      If you added the data to Nocturne yourself, dismiss the note.
    </p>
    <Button variant="outline" size="sm" onclick={dismiss} disabled={dismissing}>Dismiss</Button>
  {/if}
</div>
