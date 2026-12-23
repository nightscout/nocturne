<script lang="ts">
  import type { DataSourceDeleteResult } from "@nocturne/api-client";
  import type { Snippet } from "svelte";
  import { ConfirmDialog } from "#lib/components/ui/confirm-dialog/index.js";
  import { Checkbox } from "#lib/components/ui/checkbox/index.js";
  import AlertCircle from "@lucide/svelte/icons/circle-alert";
  import { toast } from "svelte-sonner";
  import { describeSubmitError, errorStatus } from "#lib/forms/index.js";
  import { plural } from "#lib/utils/plural.js";
  import RecordTypeCounts from "./RecordTypeCounts.svelte";

  interface Props {
    open: boolean;
    /** What the records came from, as the reader knows it. */
    name: string;
    recordCounts: [string, number][];
    /** How many days the record counts cover. Omitted for counts of every record. */
    windowDays?: number;
    /** What a 404 from the delete means, as a heading and a sentence. */
    notFound?: { title: string; message: string };
    /** The sentences for the refusal codes of this delete. */
    refusals?: Parameters<typeof describeSubmitError>[2];
    /** What the re-import choice does here, in place of the usual sentence. */
    reimportNote?: Snippet<[allowReimport: boolean]>;
    onDelete: (allowReimport: boolean) => Promise<DataSourceDeleteResult>;
    onDeleted?: () => void | Promise<void>;
  }

  let {
    open = $bindable(false),
    name,
    recordCounts,
    windowDays,
    notFound,
    refusals,
    reimportNote,
    onDelete,
    onDeleted,
  }: Props = $props();

  let isDeleting = $state(false);
  let allowReimport = $state(false);
  let failure = $state<{ title: string; error?: string } | null>(null);

  $effect(() => {
    if (open) return;
    failure = null;
    allowReimport = false;
  });

  async function confirmDelete() {
    isDeleting = true;
    failure = null;
    try {
      const result = await onDelete(allowReimport);
      if (!result.success) {
        failure = { title: "Failed to delete data", error: result.error ?? undefined };
        return;
      }

      toast.success(
        `Deleted ${plural(result.totalDeleted ?? 0, ["# record", "# records"])} from ${name}`
      );
      open = false;
      await onDeleted?.();
    } catch (e) {
      // A rejected remote function throws SvelteKit's `HttpError`, a plain
      // `{ status, body }` object and not an `Error`, so the status is what
      // separates a delete with nothing to act on from a delete that failed.
      const missing = errorStatus(e) === 404 ? notFound : undefined;
      failure = {
        title: missing?.title ?? "Failed to delete data",
        error: describeSubmitError(e, missing?.message ?? "Failed to delete data", refusals),
      };
    } finally {
      isDeleting = false;
    }
  }
</script>

<ConfirmDialog
  bind:open
  title="Permanently delete data"
  confirmLabel={allowReimport ? "Delete and allow re-import" : "Delete all data"}
  confirmationPhrase="DELETE"
  destructive
  busy={isDeleting}
  onConfirm={confirmDelete}
>
  {#snippet description()}
    Nocturne deletes all records from <strong>{name}</strong>. You cannot undo this action.
  {/snippet}

  <div class="space-y-4 text-sm">
    {#if recordCounts.length > 0}
      <div class="rounded-lg border border-destructive/30 bg-destructive/10 p-4 text-destructive">
        {#if windowDays === undefined}
          <p>Records to delete:</p>
        {:else}
          <p>Records in the last {windowDays} days:</p>
        {/if}
        <div class="mt-1">
          <RecordTypeCounts counts={recordCounts} />
        </div>
      </div>
    {/if}

    {#if failure}
      <div
        role="alert"
        class="rounded-lg border border-destructive/30 bg-destructive/10 p-4 text-destructive"
      >
        <div class="flex items-center gap-2">
          <AlertCircle class="h-5 w-5" />
          <span class="font-medium">{failure.title}</span>
        </div>
        <p class="mt-1">{failure.error}</p>
      </div>
    {/if}

    <label class="flex items-start gap-3 rounded-lg border p-4 cursor-pointer">
      <Checkbox
        id="delete-records-allow-reimport"
        class="mt-0.5"
        bind:checked={allowReimport}
        disabled={isDeleting}
      />
      <span class="space-y-1">
        <span class="block font-medium">Allow re-import</span>
        <span class="block text-muted-foreground">
          {#if reimportNote}
            {@render reimportNote(allowReimport)}
          {:else if allowReimport}
            Nocturne imports the records that {name} sends again. This includes the records that you
            deleted before.
          {:else}
            Nocturne does not import the deleted records again, even if {name}
            sends them.
          {/if}
        </span>
      </span>
    </label>
  </div>
</ConfirmDialog>
