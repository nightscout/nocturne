<script lang="ts">
  import type { EntryRecord } from "#lib/constants/entry-categories.js";
  import { getRecordZone } from "#lib/hooks/record-zone.svelte.js";
  import { entryCategoryName } from "#lib/constants/entry-category-labels.svelte.js";
  import { getEntryStyle } from "#lib/constants/entry-categories.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import { Item } from "#lib/components/ui/item/index.js";
  import { Separator } from "#lib/components/ui/separator/index.js";
  import Link from "@lucide/svelte/icons/link";
  import {
    formatDateTimeCompact,
    formatInsulinDisplay,
    formatCarbDisplay,
    bgLabel,
    bgText,
  } from "#lib/utils/formatting.js";
  import { measuredMgdl } from "#lib/utils/shown-glucose.svelte.js";

  interface Props {
    records: EntryRecord[];
    activeRecordId: string;
    onSwitch: (record: EntryRecord) => void;
  }

  let { records, activeRecordId, onSwitch }: Props = $props();

  const zone = getRecordZone();

  function getPrimaryValue(r: EntryRecord): string {
    switch (r.kind) {
      case "bolus":
        return r.data.insulin != null ? `${formatInsulinDisplay(r.data.insulin)}U` : "\u2014";
      case "carbs":
        return r.data.carbs != null ? `${formatCarbDisplay(r.data.carbs)}g` : "\u2014";
      case "bgCheck": {
        const mgdl = measuredMgdl(r.data.mgdl);
        return mgdl !== null ? `${bgText(mgdl)} ${bgLabel()}` : "\u2014";
      }
      case "note":
        return r.data.text || "\u2014";
      case "deviceEvent":
        return r.data.eventType ?? "\u2014";
      case "basalInjection":
        return r.data.units != null ? `${formatInsulinDisplay(r.data.units)}U` : "\u2014";
    }
  }

  function formatMills(mills: number | undefined): string {
    if (!mills) return "\u2014";
    return formatDateTimeCompact(mills, zone.current);
  }
</script>

{#if records.length > 1}
  <Separator />
  <div class="space-y-3">
    <h4
      class="text-xs font-medium uppercase text-muted-foreground tracking-wide flex items-center gap-2"
    >
      <Link class="h-3.5 w-3.5" />
      Linked records
      <Badge variant="secondary" size="sm" class="h-5">
        {records.length}
      </Badge>
    </h4>
    {#each records as linked (`${linked.kind}-${linked.data.id}`)}
      {@const linkedStyle = getEntryStyle(linked.kind)}
      {@const isActive = linked.data.id === activeRecordId}
      <Item
        variant="outline"
        aria-current={isActive}
        onclick={isActive ? undefined : () => onSwitch(linked)}
      >
        <div class="flex flex-1 items-center gap-2">
          <Badge variant={linkedStyle.badge}>
            {entryCategoryName(linked.kind)}
          </Badge>
          <span class="text-sm">{getPrimaryValue(linked)}</span>
          <span class="ml-auto text-xs text-muted-foreground">
            {formatMills(linked.data.mills)}
          </span>
        </div>
      </Item>
    {/each}
  </div>
{/if}
