<script lang="ts">
  import { enumValue } from "#lib/components/ui/enum-value.js";
  import type { DeviceEvent } from "#lib/api/index.js";
  import {
    DeviceEventType,
    type SitePlacement,
    type SitePlacementKind,
    type SiteRequest,
  } from "#lib/api/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Textarea } from "#lib/components/ui/textarea/index.js";
  import SitePicker from "#lib/components/sites/SitePicker.svelte";
  import * as Select from "#lib/components/ui/select/index.js";
  import Smartphone from "@lucide/svelte/icons/smartphone";
  import X from "@lucide/svelte/icons/x";
  import {
    DEVICE_EVENT_TYPES,
    getDeviceEventTypeLabel,
  } from "#lib/constants/device-event-types.svelte.js";

  interface Props {
    deviceEvent: Partial<DeviceEvent>;
    /** The kind of site the event puts in, when the form asks where it went. */
    siteKind?: SitePlacementKind;
    site?: SiteRequest | null;
    /** Set when a site is stored for the event, which this form changes and does not clear. */
    storedSite?: SitePlacement;
    onRemove?: () => void;
  }

  let {
    deviceEvent = $bindable(),
    siteKind,
    site = $bindable(null),
    storedSite,
    onRemove,
  }: Props = $props();

  const readOnly = $derived(deviceEvent.eventType === DeviceEventType.Unknown);
</script>

<div class="space-y-3">
  <div class="flex items-center justify-between">
    <div class="flex items-center gap-2 text-sm font-medium">
      <Smartphone class="h-4 w-4 text-entry-device-event" />
      Device event
    </div>
    {#if onRemove}
      <Button variant="ghost" size="icon-xs" aria-label="Remove device event" onclick={onRemove}>
        <X class="h-3.5 w-3.5" />
      </Button>
    {/if}
  </div>

  <div class="space-y-1.5">
    <Label for="device-event-type">Event type</Label>
    <Select.Root
      type="single"
      disabled={readOnly}
      value={deviceEvent.eventType ?? DeviceEventType.SiteChange}
      onValueChange={(v) => {
        deviceEvent.eventType = enumValue(DeviceEventType, v) ?? deviceEvent.eventType;
      }}
    >
      <Select.Trigger
        id="device-event-type"
        aria-describedby={readOnly ? "device-event-read-only" : undefined}
      >
        {getDeviceEventTypeLabel(deviceEvent.eventType ?? DeviceEventType.SiteChange)}
      </Select.Trigger>
      <Select.Content>
        {#each DEVICE_EVENT_TYPES as det (det)}
          <Select.Item value={det} label={getDeviceEventTypeLabel(det)} />
        {/each}
      </Select.Content>
    </Select.Root>
  </div>

  {#if readOnly}
    <p
      id="device-event-read-only"
      class="text-sm text-muted-foreground"
      data-testid="device-event-read-only"
    >
      This device event has a type that this version does not know. You cannot change it.
    </p>
  {/if}

  {#if siteKind}
    <SitePicker kind={siteKind} bind:value={site} required={!!storedSite} stored={storedSite} />
  {/if}

  <div class="space-y-1.5">
    <Label for="device-event-notes">Notes</Label>
    <Textarea
      id="device-event-notes"
      bind:value={deviceEvent.notes}
      disabled={readOnly}
      placeholder="Add notes..."
      rows={2}
    />
  </div>
</div>
