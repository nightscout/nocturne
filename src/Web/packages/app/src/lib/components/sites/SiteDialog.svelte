<!-- Records a new site, or changes a stored one. Mount it again for another site. -->
<script lang="ts">
  import { untrack } from "svelte";
  import { SitePlacementKind, type SitePlacement, type SiteRequest } from "#lib/api/index.js";
  import {
    createSitePlacement,
    getSitePlacements,
    updateSitePlacement,
  } from "#lib/api/generated/sitePlacements.generated.remote.js";
  import { getDevices } from "#lib/api/generated/patientRecords.generated.remote.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import * as Dialog from "#lib/components/ui/dialog/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import * as Select from "#lib/components/ui/select/index.js";
  import { TextareaAutosize } from "#lib/components/ui/textarea/index.js";
  import { useToastSubmission } from "#lib/forms/index.js";
  import SitePicker from "./SitePicker.svelte";
  import { refreshSiteQueries } from "./refresh-site-queries";
  import { siteKindLabel } from "./site-labels.svelte";
  import { deviceCategoryOf } from "./site-devices";
  import { clockInputMills, clockInputValue } from "#lib/utils/clock-input.js";

  interface Props {
    kind: SitePlacementKind;
    /** The stored site to change; a new one is recorded without it. */
    placement?: SitePlacement;
    /** The running tracker the new site belongs to, which gives its time and device. */
    trackerInstanceId?: string;
    onClose: () => void;
  }

  let { kind, placement, trackerInstanceId, onClose }: Props = $props();

  const id = $props.id();
  const NO_DEVICE = "none";

  /** The value of a time field, empty for no time. */
  function shown(time: string | Date | null | undefined): string {
    return time ? clockInputValue(new Date(time).getTime()) : "";
  }

  let site = $state<SiteRequest | null>(
    untrack(() =>
      placement ? { zone: placement.bodySite, orientation: placement.orientation } : null
    )
  );
  let placedAt = $state(untrack(() => shown(placement?.timestamp ?? new Date())));
  let removedAt = $state(untrack(() => shown(placement?.removedAt)));
  let notes = $state(untrack(() => placement?.notes ?? ""));
  let deviceId = $state<string>();
  const submission = useToastSubmission("Could not save the site");

  const asksTime = $derived(!trackerInstanceId);
  const asksEnd = $derived(!!placement && kind !== SitePlacementKind.Injection);
  const asksDevice = $derived(!placement && !trackerInstanceId);
  const devices = $derived(asksDevice ? getDevices() : undefined);
  const offered = $derived(
    (devices?.current ?? []).filter(
      (device) => device.isCurrent && device.deviceCategory === deviceCategoryOf(kind)
    )
  );
  const deviceName = (device: (typeof offered)[number]) =>
    [device.manufacturer, device.model].filter(Boolean).join(" ") || "Unknown device";

  /** The time as entered, or as stored when the field still shows it: the field has no seconds. */
  function timeOf(entered: string, stored: string | undefined): string | undefined {
    if (stored && entered === shown(stored)) return stored;
    return entered === "" ? undefined : new Date(clockInputMills(entered)).toISOString();
  }

  const endsBeforeStart = $derived(
    asksEnd && removedAt !== "" && placedAt !== "" && removedAt < placedAt
  );
  const canSave = $derived(!!site?.zone && !endsBeforeStart && (!asksTime || placedAt !== ""));

  async function save() {
    if (!site?.zone) return;
    // Closing takes the props away with the dialog.
    const saved = kind;
    const shared = {
      zone: site.zone,
      orientation: kind === SitePlacementKind.Injection ? undefined : site.orientation,
      placedAt: asksTime ? timeOf(placedAt, placement?.timestamp) : undefined,
      notes: notes.trim() || undefined,
    };
    await submission.run(async () => {
      if (placement?.id) {
        await updateSitePlacement({
          id: placement.id,
          request: {
            ...shared,
            removedAt: asksEnd ? timeOf(removedAt, placement.removedAt) : undefined,
          },
        }).updates(getSitePlacements);
      } else {
        await createSitePlacement({
          ...shared,
          kind,
          trackerInstanceId,
          patientDeviceId: deviceId,
        }).updates(getSitePlacements);
      }
      onClose();
      await refreshSiteQueries(saved);
    });
  }
</script>

<Dialog.Root open onOpenChange={(open) => !open && onClose()}>
  <Dialog.Content class="max-h-[90vh] overflow-y-auto sm:max-w-lg" data-testid="site-dialog">
    <Dialog.Header>
      <Dialog.Title>{placement ? "Edit body site" : "Add body site"}</Dialog.Title>
      <Dialog.Description>{siteKindLabel(kind)}</Dialog.Description>
    </Dialog.Header>

    <div class="space-y-4">
      <SitePicker {kind} bind:value={site} required />

      {#if asksTime}
        <div class="space-y-1.5">
          <Label for="{id}-placed">Placed</Label>
          <Input id="{id}-placed" type="datetime-local" bind:value={placedAt} />
        </div>
      {/if}

      {#if asksEnd}
        <div class="space-y-1.5">
          <Label for="{id}-removed">Removed (optional)</Label>
          <Input id="{id}-removed" type="datetime-local" bind:value={removedAt} />
          <p class="text-xs text-muted-foreground">
            If this is empty, the next change of the device ends the site.
          </p>
          {#if endsBeforeStart}
            <p class="text-sm text-destructive" role="alert">
              A site cannot end before it starts. Correct one of the times.
            </p>
          {/if}
        </div>
      {/if}

      {#if asksDevice && offered.length > 0}
        <div class="space-y-1.5">
          <Label for="{id}-device">Device (optional)</Label>
          <Select.Root
            type="single"
            value={deviceId ?? NO_DEVICE}
            onValueChange={(next) => (deviceId = next === NO_DEVICE ? undefined : next)}
          >
            <Select.Trigger id="{id}-device">
              {@const chosen = offered.find((device) => device.id === deviceId)}
              {chosen ? deviceName(chosen) : "No device"}
            </Select.Trigger>
            <Select.Content>
              <Select.Item value={NO_DEVICE} label="No device" />
              {#each offered as device (device.id)}
                <Select.Item value={device.id!} label={deviceName(device)} />
              {/each}
            </Select.Content>
          </Select.Root>
          <p class="text-xs text-muted-foreground">
            The next change of this device in the next 48 hours takes this site.
          </p>
        </div>
      {/if}

      <div class="space-y-1.5">
        <Label for="{id}-notes">Notes (optional)</Label>
        <TextareaAutosize id="{id}-notes" bind:value={notes} maxlength={1000} />
      </div>
    </div>

    <Dialog.Footer>
      <Button variant="outline" onclick={onClose} disabled={submission.busy}>Cancel</Button>
      <Button onclick={save} disabled={submission.busy || !canSave}>Save</Button>
    </Dialog.Footer>
  </Dialog.Content>
</Dialog.Root>
