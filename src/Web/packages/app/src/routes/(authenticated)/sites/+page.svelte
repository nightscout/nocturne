<script lang="ts">
  import { page } from "$app/state";
  import { useSearchParams } from "runed/kit";
  import { z } from "zod";
  import MapPin from "@lucide/svelte/icons/map-pin";
  import Pencil from "@lucide/svelte/icons/pencil";
  import Plus from "@lucide/svelte/icons/plus";
  import Trash2 from "@lucide/svelte/icons/trash-2";
  import X from "@lucide/svelte/icons/x";
  import { BodySite, SitePlacementKind, type SitePlacement } from "#lib/api/index.js";
  import {
    deleteSitePlacement,
    getSitePlacements,
  } from "#lib/api/generated/sitePlacements.generated.remote.js";
  import { getSiteZones } from "#lib/api/generated/siteRotations.generated.remote.js";
  import { refreshSiteQueries } from "#lib/components/sites/refresh-site-queries.js";
  import { remoteErrorMessage } from "#lib/api/remote-error.js";
  import { satisfiesScope } from "#lib/authorization/scopes.js";
  import { canChangeTenantSettings } from "#lib/authorization/tenant-settings.js";
  import BodyMap from "#lib/components/sites/BodyMap.svelte";
  import SiteArrowIcon from "#lib/components/sites/SiteArrowIcon.svelte";
  import SiteDialog from "#lib/components/sites/SiteDialog.svelte";
  import SiteSettingsCard from "#lib/components/sites/SiteSettingsCard.svelte";
  import ZoneSelect from "#lib/components/sites/ZoneSelect.svelte";
  import {
    arrowLabel,
    arrowMeaning,
    placementZoneLabel,
    siteKindLabel,
    zoneLabel,
  } from "#lib/components/sites/site-labels.svelte.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import * as Card from "#lib/components/ui/card/index.js";
  import { ConfirmDialog } from "#lib/components/ui/confirm-dialog/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import * as Tabs from "#lib/components/ui/tabs/index.js";
  import { useToastSubmission } from "#lib/forms/index.js";
  import { formatMediumDateTime } from "#lib/utils/formatting.js";

  const PAGE_SIZE = 50;

  const view = useSearchParams(
    z.object({
      kind: z.enum(SitePlacementKind).catch(SitePlacementKind.InfusionSite),
      zone: z.enum(BodySite).nullable().catch(null),
    }),
    { showDefaults: false, noScroll: true }
  );

  const canEdit = $derived(
    satisfiesScope(page.data.effectivePermissions ?? [], "devices.readwrite")
  );
  const kinds = $derived(
    Object.values(SitePlacementKind).filter(
      (kind) =>
        kind !== SitePlacementKind.Injection ||
        satisfiesScope(page.data.effectivePermissions ?? [], "treatments.read")
    )
  );
  /** The kind in the address, unless this viewer does not read it. */
  const kind = $derived(kinds.includes(view.kind) ? view.kind : SitePlacementKind.InfusionSite);
  const canSet = $derived(
    canChangeTenantSettings(page.data.effectivePermissions, page.data.refusedAsDemoSubject)
  );

  const map = $derived(getSiteZones({ kind }));
  const zones = $derived(map.current?.zones ?? []);

  let limit = $state(PAGE_SIZE);
  const history = $derived(getSitePlacements({ kind, zone: view.zone ?? undefined, limit }));
  const placements = $derived(history.current?.data ?? []);
  const total = $derived(history.current?.pagination?.total ?? 0);

  let adding = $state(false);
  let editing = $state.raw<SitePlacement>();
  let deleting = $state.raw<SitePlacement>();
  const deletion = useToastSubmission("Could not delete the site");

  function showKind(next: string) {
    view.kind = kinds.find((k) => k === next) ?? view.kind;
    limit = PAGE_SIZE;
  }

  function showZone(zone: BodySite | null) {
    view.zone = zone === view.zone ? null : zone;
    limit = PAGE_SIZE;
  }

  async function confirmDelete() {
    const id = deleting?.id;
    if (!id) return;
    await deletion.run(async () => {
      await deleteSitePlacement(id).updates(getSitePlacements);
      deleting = undefined;
      await refreshSiteQueries(kind);
    });
  }
</script>

<svelte:head>
  <title>Body sites - Nocturne</title>
</svelte:head>

<div class="container mx-auto max-w-5xl space-y-6 p-4 md:p-6">
  <header class="flex flex-wrap items-start justify-between gap-3">
    <div class="space-y-1">
      <h1 class="text-2xl font-bold">Body sites</h1>
      <p class="text-sm text-muted-foreground">
        See which places on the body were used, and which ones can rest.
      </p>
    </div>
    {#if canEdit}
      <Button onclick={() => (adding = true)}>
        <Plus class="mr-2 h-4 w-4" />
        Add body site
      </Button>
    {/if}
  </header>

  <Tabs.Root value={kind} onValueChange={showKind}>
    <Tabs.List class="h-auto flex-wrap">
      {#each kinds as kind (kind)}
        <Tabs.Trigger value={kind}>{siteKindLabel(kind)}</Tabs.Trigger>
      {/each}
    </Tabs.List>
  </Tabs.Root>

  <div class="grid gap-6 lg:grid-cols-[3fr_2fr]">
    <Card.Root>
      <Card.Header>
        <Card.Title>Body map</Card.Title>
        <Card.Description>
          {#if map.current?.historyLimited}
            You can see only the last 24 hours, so the map shows only the places that are in use.
          {:else if map.current?.suggestedZone && map.current.suggestedIsResting}
            Every place that you use still rests. {zoneLabel(map.current.suggestedZone)} has rested
            longest.
          {:else if map.current?.suggestedZone}
            Suggested next place: {zoneLabel(map.current.suggestedZone)}.
          {:else}
            Nocturne suggests a place when it knows places that you used.
          {/if}
        </Card.Description>
      </Card.Header>
      <Card.Content class="space-y-4">
        {#if map.error}
          <p class="text-sm text-destructive">
            {remoteErrorMessage(map.error, "Could not load the body map.")}
          </p>
        {:else if zones.length === 0}
          <p class="text-sm text-muted-foreground" aria-busy="true">Loading the body map.</p>
        {:else}
          <BodyMap
            {zones}
            selected={view.zone}
            suggested={map.current?.suggestedZone}
            onSelect={showZone}
          />
        {/if}
      </Card.Content>
    </Card.Root>

    <Card.Root>
      <Card.Header>
        <Card.Title>History</Card.Title>
        <Card.Description>
          Select a place on the map to see only its sites.
          {#if placements.some((placement) => placement.arrow)}
            {arrowMeaning()}
          {/if}
        </Card.Description>
      </Card.Header>
      <Card.Content class="space-y-4">
        <div class="flex items-end gap-2">
          <div class="grow space-y-1.5">
            <Label for="site-zone-filter">Place</Label>
            <ZoneSelect
              id="site-zone-filter"
              {zones}
              value={view.zone}
              onSelect={(zone) => zone !== view.zone && showZone(zone)}
              placeholder="All places"
            />
          </div>
          {#if view.zone}
            <Button
              variant="outline"
              size="icon"
              aria-label="Show all places"
              onclick={() => showZone(null)}
            >
              <X class="h-4 w-4" />
            </Button>
          {/if}
        </div>

        {#if history.error}
          <p class="text-sm text-destructive">
            {remoteErrorMessage(history.error, "Could not load the sites.")}
          </p>
        {:else if !history.current}
          <p class="text-sm text-muted-foreground" aria-busy="true">Loading the sites.</p>
        {:else if placements.length === 0}
          <p class="text-sm text-muted-foreground" data-testid="no-sites">
            {view.zone ? "No sites are recorded in this place." : "No sites are recorded."}
          </p>
        {:else}
          <ul class="divide-y" data-testid="site-history">
            {#each placements as placement (placement.id)}
              <li class="flex items-start justify-between gap-2 py-3">
                <div class="min-w-0 space-y-1 text-sm">
                  <p class="flex flex-wrap items-center gap-2 font-medium">
                    <MapPin class="h-4 w-4 text-muted-foreground" aria-hidden="true" />
                    {placementZoneLabel(placement)}
                    {#if !placement.removedAt}
                      <Badge variant="secondary">In use</Badge>
                    {/if}
                  </p>
                  <p class="text-muted-foreground">
                    {#if kind === SitePlacementKind.Injection || !placement.removedAt}
                      {formatMediumDateTime(placement.timestamp)}
                    {:else}
                      {formatMediumDateTime(placement.timestamp)} to
                      {formatMediumDateTime(placement.removedAt)}
                    {/if}
                  </p>
                  {#if placement.arrow}
                    <p class="flex items-center gap-1 text-muted-foreground">
                      Arrow: {arrowLabel(placement.arrow)}
                      <SiteArrowIcon arrow={placement.arrow} />
                    </p>
                  {/if}
                  {#if placement.notes}
                    <p class="break-words">{placement.notes}</p>
                  {/if}
                </div>
                {#if canEdit}
                  <div class="flex shrink-0 gap-1">
                    <Button
                      variant="ghost"
                      size="icon"
                      aria-label="Edit {placementZoneLabel(placement)}"
                      onclick={() => (editing = placement)}
                    >
                      <Pencil class="h-4 w-4" />
                    </Button>
                    <Button
                      variant="ghost"
                      size="icon"
                      aria-label="Delete {placementZoneLabel(placement)}"
                      onclick={() => (deleting = placement)}
                    >
                      <Trash2 class="h-4 w-4" />
                    </Button>
                  </div>
                {/if}
              </li>
            {/each}
          </ul>
          {#if placements.length < total}
            <Button variant="outline" class="w-full" onclick={() => (limit += PAGE_SIZE)}>
              Show more
            </Button>
          {/if}
        {/if}
      </Card.Content>
    </Card.Root>
  </div>

  {#if canSet}
    <SiteSettingsCard />
  {/if}
</div>

{#if adding}
  <SiteDialog {kind} onClose={() => (adding = false)} />
{/if}
{#if editing}
  {#key editing.id}
    <SiteDialog {kind} placement={editing} onClose={() => (editing = undefined)} />
  {/key}
{/if}
<ConfirmDialog
  open={!!deleting}
  onOpenChange={(open) => !open && (deleting = undefined)}
  title="Delete this body site?"
  confirmLabel="Delete"
  destructive
  busy={deletion.busy}
  onConfirm={confirmDelete}
>
  {#snippet description()}
    The device change or injection that it belongs to stays.
  {/snippet}
</ConfirmDialog>
