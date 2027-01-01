<script lang="ts">
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import { formatNumericDate } from "#lib/utils/formatting.js";
  import { goto } from "$app/navigation";
  import { resolve } from "$app/paths";
  import { page } from "$app/state";
  import { satisfiesScope } from "#lib/authorization/scopes.js";
  import * as Card from "#lib/components/ui/card/index.js";
  import { ConfirmDialog } from "#lib/components/ui/confirm-dialog/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import ClockIcon from "@lucide/svelte/icons/clock";
  import Plus from "@lucide/svelte/icons/plus";
  import Trash2 from "@lucide/svelte/icons/trash-2";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import MonitorSmartphone from "@lucide/svelte/icons/monitor-smartphone";
  import { EmptyState } from "#lib/components/shared/index.js";
  import { toast } from "svelte-sonner";
  import { useToastSubmission } from "#lib/forms/index.js";
  import { remoteErrorMessage } from "#lib/api/remote-error.js";
  import { refreshOnVisible } from "#lib/utils/refresh-on-return.svelte.js";
  import {
    list as listClockFaces,
    create as createClockFace,
    remove as removeClockFace,
    getById as getClockFaceById,
  } from "#lib/api/generated/clockFaces.generated.remote.js";
  import { getClockFaceParts } from "#lib/api/generated/clockFaceDatas.generated.remote.js";
  import { newClockName } from "#lib/clock-builder/labels.svelte.js";
  import ClockFacePreview from "#lib/components/clock/ClockFacePreview.svelte";
  import ClockScreenBadge from "#lib/components/clock/ClockScreenBadge.svelte";
  import ClockScreenSetupDialog from "#lib/components/clock/ClockScreenSetupDialog.svelte";

  const clockFacesQuery = listClockFaces();
  // Each face's screen status changes without any action on this page.
  refreshOnVisible(() => void clockFacesQuery.refresh(), 60_000);
  const canManage = $derived(
    satisfiesScope(page.data.effectivePermissions ?? [], "sharing.manage")
  );

  let creating = $state(false);
  const deletion = useToastSubmission("Could not delete the clock. Try again.");
  let deleteDialogOpen = $state(false);
  let clockFaceToDelete = $state<{ id: string; name: string } | null>(null);

  let setupFace = $state<{ id: string; name: string } | null>(null);
  let setupOpen = $state(false);
  // Read only once a member opens the sheet, for what it says about alerts.
  const setupFaceQuery = $derived(setupFace ? getClockFaceById(setupFace.id) : null);
  const setupPartsQuery = $derived(setupFace ? getClockFaceParts() : null);

  function openSetup(id: string, name: string) {
    setupFace = { id, name };
    setupOpen = true;
  }

  async function handleCreate() {
    creating = true;
    try {
      const result = await createClockFace({ name: newClockName() });
      if (result.id) {
        goto(resolve("/(authenticated)/clock/config/[id]", { id: result.id }));
      } else {
        toast.error("Could not create the clock. Try again.");
      }
    } catch (err) {
      console.error("Failed to create clock face:", err);
      toast.error(describeSubmitError(err, "Could not create the clock. Try again."));
    } finally {
      creating = false;
    }
  }

  function openDeleteDialog(id: string, name: string) {
    clockFaceToDelete = { id, name };
    deleteDialogOpen = true;
  }

  async function confirmDelete() {
    const target = clockFaceToDelete;
    if (!target) return;

    await deletion.run(async () => {
      await removeClockFace(target.id);
      toast.success("Clock deleted");
      deleteDialogOpen = false;
      clockFaceToDelete = null;
    });
  }
</script>

<svelte:head>
  <title>Clock - Nocturne</title>
</svelte:head>

<div
  class="@container min-h-dvh overflow-y-auto bg-background p-4 text-foreground @md:p-6 @3xl:p-8"
>
  <div class="mx-auto max-w-4xl">
    <div class="mb-8 flex flex-wrap items-center justify-between gap-4">
      <div>
        <h1 class="text-2xl font-bold @lg:text-3xl">Clock</h1>
        <p class="mt-1 text-muted-foreground">
          {canManage
            ? "Create a clock that shows live glucose on a screen."
            : "The clocks that you made."}
        </p>
      </div>
      {#if canManage}
        <Button onclick={handleCreate} disabled={creating}>
          {#if creating}
            <Loader2 class="size-4 animate-spin" />
          {:else}
            <Plus class="size-4" />
          {/if}
          New clock
        </Button>
      {/if}
    </div>

    <svelte:boundary>
      {#snippet pending()}
        <div class="flex items-center justify-center py-12">
          <ClockIcon class="size-8 animate-pulse text-muted-foreground" />
        </div>
      {/snippet}
      {#snippet failed(error, reset)}
        <Card.Root variant="destructive">
          <Card.Content class="py-8 text-center space-y-3">
            <p class="text-destructive">
              {remoteErrorMessage(error, "Could not load the clocks. Try again.")}
            </p>
            <Button variant="outline" onclick={reset}>Retry</Button>
          </Card.Content>
        </Card.Root>
      {/snippet}

      {@const clockFaces = (await clockFacesQuery) ?? []}

      {#if clockFaces.length === 0 && canManage}
        <EmptyState
          art="clock"
          variant="dashed"
          title="No clocks yet"
          headingLevel={3}
          body="Create a clock to show live glucose on a phone, a tablet or a monitor."
        >
          {#snippet action()}
            <Button onclick={handleCreate} disabled={creating}>
              {#if creating}
                <Loader2 class="size-4 animate-spin" />
              {:else}
                <Plus class="size-4" />
              {/if}
              New clock
            </Button>
          {/snippet}
        </EmptyState>
      {:else if clockFaces.length === 0}
        <EmptyState art="clock" variant="dashed" title="No clocks yet" headingLevel={3} />
      {:else}
        <!-- Clock Face Grid -->
        <div class="grid gap-4 @lg:grid-cols-2 @3xl:grid-cols-3">
          {#each clockFaces as face (face.id)}
            <Card.Root interactive class="group relative">
              <!-- Each preview reads its own query's state rather than awaiting it: an await here
                   is work the enclosing boundary has to finish before it can show the list at all,
                   and one preview that never resolves holds the whole page on its placeholder. -->
              <div class="h-32 overflow-hidden">
                <ClockFacePreview faceId={face.id} />
              </div>

              <Card.Content class="p-4">
                <div class="flex items-start justify-between">
                  <div>
                    <Card.Title class="font-semibold">
                      <!-- The link covers the card, so the whole card opens the clock; the buttons
                           sit above it. -->
                      <a
                        href={resolve("/(unauthenticated)/clock/[id]", { id: face.id ?? "" })}
                        class="outline-none focus-visible:after:outline-hidden after:absolute after:inset-0 after:rounded-xl focus-visible:after:ring-2 focus-visible:after:ring-ring"
                      >
                        {face.name || newClockName()}
                      </a>
                    </Card.Title>
                    <Card.Description size="sm">
                      {#if face.updatedAt}
                        Updated {formatNumericDate(new Date(face.updatedAt))}
                      {:else if face.createdAt}
                        Created {formatNumericDate(new Date(face.createdAt))}
                      {/if}
                    </Card.Description>
                    <ClockScreenBadge screen={face.screen} class="mt-2" />
                  </div>
                  {#if canManage}
                    <Button
                      variant="ghost-destructive"
                      size="icon"
                      reveal
                      class="relative z-10"
                      aria-label={`Delete ${face.name || newClockName()}`}
                      onclick={() => openDeleteDialog(face.id ?? "", face.name || newClockName())}
                    >
                      <Trash2 />
                    </Button>
                  {/if}
                </div>

                <div class="relative z-10 mt-4 flex gap-2">
                  {#if canManage}
                    <Button
                      variant="outline"
                      size="sm"
                      class="flex-1"
                      onclick={() => goto(resolve(`clock/config/${face.id}`))}
                    >
                      Edit
                    </Button>
                  {/if}
                  <Button
                    size="sm"
                    class="flex-1"
                    onclick={() => goto(resolve(`clock/${face.id}`))}
                  >
                    Open
                  </Button>
                </div>
                {#if canManage}
                  <Button
                    variant="outline"
                    size="sm"
                    class="relative z-10 mt-2 w-full"
                    onclick={() => openSetup(face.id ?? "", face.name ?? "")}
                  >
                    <MonitorSmartphone class="size-4" />
                    Set up a screen
                  </Button>
                {/if}
              </Card.Content>
            </Card.Root>
          {/each}
        </div>
      {/if}
    </svelte:boundary>
  </div>
</div>

{#if setupFace}
  <ClockScreenSetupDialog
    open={setupOpen}
    onOpenChange={(open) => (setupOpen = open)}
    faceId={setupFace.id}
    faceName={setupFace.name || undefined}
    settings={setupFaceQuery?.current?.config?.settings}
    settingsFailed={!!setupFaceQuery?.error}
    parts={setupPartsQuery?.current}
    partsFailed={!!setupPartsQuery?.error}
  />
{/if}

<!-- Delete Confirmation Dialog -->
<ConfirmDialog
  bind:open={deleteDialogOpen}
  title="Delete clock"
  confirmLabel="Delete"
  destructive
  busy={deletion.busy}
  onConfirm={confirmDelete}
>
  {#snippet description()}
    Delete "{clockFaceToDelete?.name}"? In about one minute, each screen that shows this clock stops
    showing it. You cannot undo this.
  {/snippet}
</ConfirmDialog>
