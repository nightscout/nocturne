<script lang="ts">
  import * as Dialog from "#lib/components/ui/dialog/index.js";
  import { ConfirmDialog } from "#lib/components/ui/confirm-dialog/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import Sparkles from "@lucide/svelte/icons/sparkles";
  import CheckCircle from "@lucide/svelte/icons/circle-check-big";
  import AlertCircle from "@lucide/svelte/icons/circle-alert";
  import Trash2 from "@lucide/svelte/icons/trash-2";
  import { deleteDemoData as deleteDemoDataRemote } from "#lib/api/generated/services.generated.remote.js";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import { canChangeTenantSettings } from "#lib/authorization/tenant-settings.js";
  import { page } from "$app/state";
  import { plural } from "#lib/utils/plural.js";

  interface Props {
    open: boolean;
    onDeleteComplete?: () => Promise<void>;
  }

  let { open = $bindable(false), onDeleteComplete }: Props = $props();

  const canManage = $derived(
    canChangeTenantSettings(page.data.effectivePermissions, page.data.refusedAsDemoSubject)
  );

  let isDeletingDemo = $state(false);
  let showConfirm = $state(false);
  let demoDeleteResult = $state<{
    success?: boolean;
    totalDeleted?: number;
    error?: string;
  } | null>(null);

  // Reset state when opening
  $effect(() => {
    if (open) {
      demoDeleteResult = null;
    }
  });

  async function deleteDemoData() {
    isDeletingDemo = true;
    demoDeleteResult = null;
    try {
      const result = await deleteDemoDataRemote();
      demoDeleteResult = {
        success: result.success ?? false,
        totalDeleted: result.totalDeleted,
        error: result.error ?? undefined,
      };
      if (result.success) {
        showConfirm = false;
        await onDeleteComplete?.();
      }
    } catch (e) {
      demoDeleteResult = {
        success: false,
        error: describeSubmitError(e, "Failed to delete demo data"),
      };
    } finally {
      isDeletingDemo = false;
    }
  }
</script>

<Dialog.Root bind:open>
  <Dialog.Content class="max-w-md">
    <Dialog.Header>
      <Dialog.Title class="flex items-center gap-2">
        <Sparkles class="h-5 w-5 text-demo" />
        Demo data
      </Dialog.Title>
      <Dialog.Description>
        Manage the simulated demo data in your Nocturne instance
      </Dialog.Description>
    </Dialog.Header>

    <div class="space-y-4 py-4">
      {#if demoDeleteResult}
        {#if demoDeleteResult.success}
          <div class="rounded-lg border border-success/30 bg-success/10 p-4">
            <div class="flex items-center gap-2 text-success">
              <CheckCircle class="h-5 w-5" />
              <span class="font-medium">Demo data deleted</span>
            </div>
            <p class="text-sm text-success mt-1">
              Deleted {plural(demoDeleteResult.totalDeleted ?? 0, ["# record", "# records"])}
            </p>
          </div>
        {:else}
          <div class="rounded-lg border border-destructive/30 bg-destructive/10 p-4">
            <div class="flex items-center gap-2 text-destructive">
              <AlertCircle class="h-5 w-5" />
              <span class="font-medium">Failed to delete demo data</span>
            </div>
            <p class="text-sm text-destructive mt-1">
              {demoDeleteResult.error}
            </p>
          </div>
        {/if}
      {:else}
        <div class="rounded-lg border border-demo/30 bg-demo/5 p-4">
          <p class="text-sm text-demo">
            <strong>This is demo data</strong>: synthetic glucose readings generated for testing and
            demonstration purposes.
          </p>
        </div>

        <div class="space-y-3">
          <p class="text-sm text-muted-foreground">
            You can safely delete all demo data. It is easy to regenerate:
          </p>
          <ul class="text-sm text-muted-foreground list-disc list-inside space-y-1">
            <li>Restart the demo service to regenerate data</li>
            <li>Only demo-generated data will be deleted</li>
            <li>Your real health data (if any) is not affected</li>
          </ul>
        </div>
      {/if}
    </div>

    <Dialog.Footer>
      <Button variant="outline" onclick={() => (open = false)}>Close</Button>
      {#if canManage && !demoDeleteResult?.success}
        <Button
          variant="destructive"
          onclick={() => (showConfirm = true)}
          disabled={isDeletingDemo}
        >
          <Trash2 class="h-4 w-4" />
          Delete demo data
        </Button>
      {/if}
    </Dialog.Footer>
  </Dialog.Content>
</Dialog.Root>

<ConfirmDialog
  bind:open={showConfirm}
  title="Permanently delete demo data"
  confirmLabel="Delete demo data"
  confirmationPhrase="DELETE"
  destructive
  busy={isDeletingDemo}
  onConfirm={deleteDemoData}
>
  {#snippet description()}
    Nocturne deletes all demo data. Your real health data is not affected. You cannot undo this
    action.
  {/snippet}

  {#if demoDeleteResult?.success === false}
    <p role="alert" class="text-sm text-destructive">{demoDeleteResult.error}</p>
  {/if}
</ConfirmDialog>
