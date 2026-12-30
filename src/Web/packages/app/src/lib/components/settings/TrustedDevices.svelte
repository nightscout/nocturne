<script lang="ts">
  import { createMessageState } from "#lib/hooks/message-state.svelte.js";
  import MessageBanner from "#lib/forms/MessageBanner.svelte";
  import { Button } from "#lib/components/ui/button/index.js";
  import * as Card from "#lib/components/ui/card/index.js";
  import { ConfirmDialog } from "#lib/components/ui/confirm-dialog/index.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import MonitorSmartphone from "@lucide/svelte/icons/monitor-smartphone";
  import Trash2 from "@lucide/svelte/icons/trash-2";
  import Clock from "@lucide/svelte/icons/clock";
  import LoaderCircle from "@lucide/svelte/icons/loader-circle";
  import { EmptyState, ReadFailed, ReadPending } from "#lib/components/shared/index.js";
  import { formatMediumDate } from "#lib/utils/formatting.js";
  import { list, revoke, revokeAll } from "#lib/api/generated/trustedDevices.generated.remote.js";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import { confirmIdentity } from "#lib/components/auth/confirm-identity.svelte.js";

  const devicesQuery = list();
  const devices = $derived(devicesQuery.current ?? []);

  let isRemoving = $state<string | null>(null);
  let isRemovingAll = $state(false);

  const message = createMessageState({ clearAfterMs: 3000 });

  async function handleRemove(id: string) {
    isRemoving = id;
    message.clear();
    try {
      await revoke(id);
      message.success("Device removed.", { wash: false });
    } catch (err) {
      confirmIdentity.askAfterRefusal(err);
      message.error(describeSubmitError(err, "Could not remove the device. Try again."));
    } finally {
      isRemoving = null;
    }
  }

  async function handleRemoveAll() {
    isRemovingAll = true;
    message.clear();
    try {
      await revokeAll();
      message.success("All trusted devices removed.", { wash: false });
    } catch (err) {
      confirmIdentity.askAfterRefusal(err);
      message.error(describeSubmitError(err, "Could not remove the trusted devices. Try again."));
    } finally {
      isRemovingAll = false;
    }
  }
</script>

<div class="space-y-4">
  <div class="flex flex-wrap items-start justify-between gap-3">
    <div class="space-y-1">
      <h2 class="text-lg font-semibold tracking-tight">Trusted devices</h2>
      <p class="text-sm text-muted-foreground">
        Devices that sign in without an authenticator code
      </p>
    </div>
    {#if devices.length > 1}
      <ConfirmDialog
        title="Remove all trusted devices"
        confirmLabel="Remove all"
        onConfirm={handleRemoveAll}
      >
        {#snippet trigger(props)}
          <Button
            {...props}
            type="button"
            variant="outline"
            size="sm"
            class="shrink-0"
            disabled={isRemovingAll}
          >
            {#if isRemovingAll}
              <LoaderCircle class="mr-1.5 h-3.5 w-3.5 animate-spin" />
            {:else}
              <Trash2 class="mr-1.5 h-3.5 w-3.5" />
            {/if}
            Remove all
          </Button>
        {/snippet}
        {#snippet description()}
          The next sign-in on each device will need an authenticator code. The devices stay signed
          in.
        {/snippet}
      </ConfirmDialog>
    {/if}
  </div>

  <MessageBanner message={message.current} />

  {#if devicesQuery.current === undefined && devicesQuery.error}
    <ReadFailed message="Could not load the trusted devices. Reload the page to try again." />
  {:else if devicesQuery.current === undefined}
    <ReadPending />
  {:else if devices.length === 0}
    <EmptyState
      art="phone"
      variant="card"
      title="No trusted devices"
      body="To trust a device, select “Trust this device” when you enter your authenticator code."
    />
  {:else}
    {#each devices as device (device.id)}
      <Card.Root>
        <Card.Header>
          <div class="flex items-start justify-between gap-4">
            <div class="flex items-start gap-3 flex-1 min-w-0">
              <div
                class="mt-0.5 flex h-9 w-9 shrink-0 items-center justify-center rounded-lg bg-muted"
              >
                <MonitorSmartphone class="h-4.5 w-4.5 text-muted-foreground" />
              </div>
              <div class="space-y-1 min-w-0">
                <Card.Title class="flex items-center gap-2 flex-wrap">
                  <span class="truncate">
                    {device.deviceDescription ?? "Unknown device"}
                  </span>
                  {#if device.isCurrent}
                    <Badge variant="secondary" class="shrink-0">This device</Badge>
                  {/if}
                </Card.Title>
                <Card.Description>
                  <span class="flex flex-wrap gap-x-4 gap-y-1 text-xs text-muted-foreground">
                    {#if device.createdAt}
                      <span>Trusted {formatMediumDate(device.createdAt)}</span>
                    {/if}
                    {#if device.expiresAt}
                      <span class="flex items-center gap-1.5">
                        <Clock class="h-3 w-3" />
                        Expires {formatMediumDate(device.expiresAt)}
                      </span>
                    {/if}
                  </span>
                </Card.Description>
              </div>
            </div>
            <ConfirmDialog
              title="Remove trusted device"
              confirmLabel="Remove"
              onConfirm={() => handleRemove(device.id!)}
            >
              {#snippet trigger(props)}
                <Button
                  {...props}
                  type="button"
                  variant="outline-destructive"
                  size="sm"
                  class="shrink-0"
                  disabled={isRemoving === device.id}
                >
                  {#if isRemoving === device.id}
                    <LoaderCircle class="mr-1.5 h-3.5 w-3.5 animate-spin" />
                  {:else}
                    <Trash2 class="mr-1.5 h-3.5 w-3.5" />
                  {/if}
                  Remove
                </Button>
              {/snippet}
              {#snippet description()}
                {#if device.deviceDescription}
                  The next sign-in on {device.deviceDescription} will need an authenticator code.
                  The device stays signed in.
                {:else}
                  The next sign-in on this device will need an authenticator code. The device stays
                  signed in.
                {/if}
              {/snippet}
            </ConfirmDialog>
          </div>
        </Card.Header>
      </Card.Root>
    {/each}
  {/if}
</div>
