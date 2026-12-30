<!--
  Asks where on the body something went, with the zone states and the suggestion of the API. Nothing
  is selected at the start: a person who passes over the picker records no site, and a wrong one is
  never stored for them.
-->
<script lang="ts">
  import {
    SiteArrow,
    SitePlacementKind,
    type BodySite,
    type SitePlacement,
    type SiteRequest,
  } from "#lib/api/index.js";
  import { getSiteZones } from "#lib/api/generated/siteRotations.generated.remote.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { enumValue } from "#lib/components/ui/enum-value.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import * as Select from "#lib/components/ui/select/index.js";
  import BodyMap from "./BodyMap.svelte";
  import ZoneSelect from "./ZoneSelect.svelte";
  import SiteArrowIcon from "./SiteArrowIcon.svelte";
  import { arrowLabel, arrowMeaning, placementZoneLabel, zoneLabel } from "./site-labels.svelte";

  interface Props {
    kind: SitePlacementKind;
    value: SiteRequest | null;
    /** Set when the person must select a place, so that there is nothing to clear. */
    required?: boolean;
    /** The stored site that the form changes, which can have a name that no zone has. */
    stored?: SitePlacement;
  }

  let { kind, value = $bindable(), required = false, stored }: Props = $props();

  const id = $props.id();
  const NO_ARROW = "none";

  const map = $derived(getSiteZones({ kind }));
  const zones = $derived(map.current?.zones ?? []);
  const suggested = $derived(map.current?.suggestedZone);
  const selected = $derived(value?.zone ?? null);

  let showAll = $state(false);
  const hasUnusual = $derived(zones.some((zone) => !zone.isTypical));
  // The selected zone stays on the map, or its mark would go when the unusual places are hidden.
  const shown = $derived(
    zones.filter((zone) => showAll || zone.isTypical || zone.zone === selected)
  );

  function select(zone: BodySite) {
    value = { ...value, zone };
  }
</script>

<div class="space-y-3" data-testid="site-picker">
  <Label for="{id}-zone">Place on the body {required ? "" : "(optional)"}</Label>

  {#if map.error}
    <p class="text-sm text-muted-foreground">
      Nocturne could not load the body map. You can record the place later.
    </p>
  {:else if zones.length === 0}
    <p class="text-sm text-muted-foreground" aria-busy="true">Loading the body map.</p>
  {:else}
    {#if suggested && selected !== suggested}
      <div class="space-y-1">
        <Button type="button" variant="outline" size="sm" onclick={() => select(suggested)}>
          Use {zoneLabel(suggested)}
        </Button>
        <p class="text-xs text-muted-foreground">
          {#if map.current?.suggestedIsResting}
            No place that you use has rested long enough. This one has rested longest.
          {:else}
            Of the places that you use, this one has rested longest.
          {/if}
        </p>
      </div>
    {/if}

    <BodyMap zones={shown} {selected} {suggested} onSelect={select} />
    <ZoneSelect
      id="{id}-zone"
      zones={shown}
      value={selected}
      onSelect={select}
      selectedLabel={
        stored && selected === stored.bodySite ? placementZoneLabel(stored) : undefined
      }
    />

    <div class="flex flex-wrap gap-2">
      {#if hasUnusual}
        <Button type="button" variant="ghost" size="sm" onclick={() => (showAll = !showAll)}>
          {showAll ? "Show usual places only" : "Show all places"}
        </Button>
      {/if}
      {#if selected && !required}
        <Button type="button" variant="ghost" size="sm" onclick={() => (value = null)}>
          Clear the place
        </Button>
      {/if}
    </div>

    {#if selected && kind !== SitePlacementKind.Injection}
      <div class="space-y-1.5">
        <Label for="{id}-arrow">Arrow (optional)</Label>
        <Select.Root
          type="single"
          value={value?.arrow ?? NO_ARROW}
          onValueChange={(next) => {
            value = { ...value, arrow: enumValue(SiteArrow, next) };
          }}
        >
          <Select.Trigger id="{id}-arrow">
            {#if value?.arrow}
              <span class="flex items-center gap-2">
                <SiteArrowIcon arrow={value.arrow} />
                {arrowLabel(value.arrow)}
              </span>
            {:else}
              Not recorded
            {/if}
          </Select.Trigger>
          <Select.Content>
            <Select.Item value={NO_ARROW} label="Not recorded" />
            {#each Object.values(SiteArrow) as arrow (arrow)}
              <Select.Item value={arrow} label={arrowLabel(arrow)}>
                <SiteArrowIcon {arrow} />
                {arrowLabel(arrow)}
              </Select.Item>
            {/each}
          </Select.Content>
        </Select.Root>
        <p class="text-xs text-muted-foreground">{arrowMeaning()}</p>
      </div>
    {/if}
  {/if}
</div>
