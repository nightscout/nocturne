<script lang="ts">
  import { page } from "$app/state";
  import { formatMediumDateTime } from "#lib/utils/formatting.js";
  import * as Card from "#lib/components/ui/card/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import { ConfirmDialog } from "#lib/components/ui/confirm-dialog/index.js";
  import Weight from "@lucide/svelte/icons/weight";
  import Plus from "@lucide/svelte/icons/plus";
  import Trash2 from "@lucide/svelte/icons/trash-2";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import { Artwork } from "water-ui";
  import { weightScaleArtwork } from "#lib/watercolour-icons.js";
  import {
    CannotChangeNote,
    EmptyState,
    ReadFailed,
    ReadPending,
  } from "#lib/components/shared/index.js";
  import { satisfiesScope } from "#lib/authorization/scopes.js";
  import * as bw from "#lib/api/generated/bodyWeights.generated.remote.js";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import type { BodyWeight } from "#lib/api/index.js";

  const weightsQuery = bw.getBodyWeights({ count: 100, skip: 0 });
  const entries = $derived<BodyWeight[]>(weightsQuery.current ?? []);

  let newWeightKg = $state("");
  let newDate = $state(""); // datetime-local "YYYY-MM-DDTHH:mm"
  const canWrite = $derived(
    satisfiesScope(page.data.effectivePermissions ?? [], "therapy.readwrite")
  );

  let saving = $state(false);
  let errorMessage = $state<string | null>(null);

  let pendingDelete = $state<BodyWeight | null>(null);

  function formatMills(mills: number | undefined): string {
    if (!mills) return "";
    return formatMediumDateTime(mills);
  }

  async function addEntry() {
    const kg = Number(newWeightKg);
    if (!newWeightKg || Number.isNaN(kg)) return;
    saving = true;
    errorMessage = null;
    try {
      await bw
        .create({
          weightKg: kg,
          mills: newDate ? new Date(newDate).getTime() : Date.now(),
        })
        .updates(bw.getBodyWeights);
      newWeightKg = "";
      newDate = "";
    } catch (e) {
      errorMessage = describeSubmitError(e, "Failed to add entry");
    } finally {
      saving = false;
    }
  }

  async function confirmDelete() {
    const entry = pendingDelete;
    pendingDelete = null;
    if (!entry?._id) return;
    try {
      await bw
        .deleteBodyWeight(entry._id)
        .updates(
          weightsQuery.withOverride((current) => current.filter((e) => e._id !== entry._id))
        );
    } catch (e) {
      errorMessage = describeSubmitError(e, "Failed to delete entry");
    }
  }
</script>

<svelte:head>
  <title>Weight history - Settings - Nocturne</title>
</svelte:head>

<div class="@container mx-auto max-w-2xl space-y-6 p-4">
  <div class="flex items-center gap-4">
    <Artwork
      icon={weightScaleArtwork}
      palette="moss"
      motion="auto"
      autoplay="once"
      class="size-20 shrink-0 @md:size-48"
    />
    <div class="space-y-1">
      <h1 class="text-xl font-semibold">Weight history</h1>
      <p class="text-muted-foreground text-sm">
        Your weight over time. Each entry is dated when it was recorded.
        {#if canWrite}
          When you edit your current weight on the Patient record page, a new entry is added here.
          The last entry is not overwritten.
        {/if}
      </p>
    </div>
  </div>

  {#if !canWrite}
    <CannotChangeNote of="page" />
  {/if}

  <Card.Root>
    <Card.Header>
      <Card.Title>Recorded weights</Card.Title>
    </Card.Header>
    <Card.Content class="space-y-4">
      {#if weightsQuery.current === undefined && weightsQuery.error}
        <ReadFailed compact message="Could not load the weights. Reload the page to try again." />
      {:else if weightsQuery.current === undefined}
        <ReadPending />
      {:else if entries.length === 0}
        <EmptyState
          art={weightScaleArtwork}
          title={page.data.limitTo24Hours ? "No entries in the last 24 hours" : "No entries yet"}
        />
      {:else}
        <ul class="divide-border divide-y">
          {#each entries as entry (entry._id)}
            <li class="flex items-center justify-between gap-3 py-2">
              <div class="flex items-center gap-2">
                <Weight class="text-muted-foreground size-4 shrink-0" />
                <div>
                  <div class="text-sm font-medium">{entry.weightKg} kg</div>
                  <div class="text-muted-foreground text-xs">{formatMills(entry.mills)}</div>
                </div>
              </div>
              {#if canWrite}
                <Button
                  variant="ghost"
                  size="icon"
                  aria-label="Delete entry"
                  onclick={() => (pendingDelete = entry)}
                >
                  <Trash2 class="size-4" />
                </Button>
              {/if}
            </li>
          {/each}
        </ul>
      {/if}
    </Card.Content>
  </Card.Root>

  {#if canWrite}
    <Card.Root>
      <Card.Header>
        <Card.Title>Add an entry</Card.Title>
      </Card.Header>
      <Card.Content class="space-y-4">
        <div class="grid gap-3 @md:grid-cols-2">
          <div class="space-y-1.5">
            <Label for="weight-kg">Weight (kg)</Label>
            <Input
              id="weight-kg"
              type="number"
              step="0.1"
              min="0"
              bind:value={newWeightKg}
              placeholder="For example, 70"
            />
          </div>
          <div class="space-y-1.5">
            <Label for="weight-date">Recorded at</Label>
            <Input
              id="weight-date"
              type="datetime-local"
              bind:value={newDate}
              placeholder="Defaults to now"
            />
          </div>
        </div>

        {#if errorMessage}
          <p class="text-destructive text-sm">{errorMessage}</p>
        {/if}

        <Button onclick={addEntry} disabled={saving || !newWeightKg}>
          {#if saving}
            <Loader2 class="size-4 animate-spin" />
          {:else}
            <Plus class="size-4" />
          {/if}
          Add entry
        </Button>
      </Card.Content>
    </Card.Root>
  {/if}
</div>

<ConfirmDialog
  open={pendingDelete !== null}
  onOpenChange={(o) => {
    if (!o) pendingDelete = null;
  }}
  title="Delete this entry?"
  confirmLabel="Delete"
  onConfirm={confirmDelete}
>
  {#snippet description()}
    {#if pendingDelete}
      Remove the {pendingDelete.weightKg} kg entry from {formatMills(pendingDelete.mills)}.
    {/if}
  {/snippet}
</ConfirmDialog>
