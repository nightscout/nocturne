<script lang="ts">
  import type { BodySite, SiteZone } from "#lib/api/index.js";
  import * as Select from "#lib/components/ui/select/index.js";
  import { zoneLabel, zoneStateLabel } from "./site-labels.svelte";

  interface Props {
    id: string;
    zones: SiteZone[];
    value: BodySite | null;
    onSelect: (zone: BodySite) => void;
    placeholder?: string;
  }

  let { id, zones, value, onSelect, placeholder = "Select a place" }: Props = $props();
</script>

<Select.Root
  type="single"
  value={value ?? ""}
  onValueChange={(next) => {
    const zone = zones.find((z) => z.zone === next)?.zone;
    if (zone) onSelect(zone);
  }}
>
  <Select.Trigger {id} class="w-full">{value ? zoneLabel(value) : placeholder}</Select.Trigger>
  <Select.Content>
    {#each zones as zone (zone.zone)}
      <Select.Item value={zone.zone!} label={zoneLabel(zone.zone!)}>
        <span class="flex w-full justify-between gap-3">
          {zoneLabel(zone.zone!)}
          {#if zone.state}
            <span class="text-muted-foreground">{zoneStateLabel(zone.state)}</span>
          {/if}
        </span>
      </Select.Item>
    {/each}
  </Select.Content>
</Select.Root>
