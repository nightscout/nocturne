<script lang="ts">
  import * as Card from "#lib/components/ui/card/index.js";
  import * as Sheet from "#lib/components/ui/sheet/index.js";
  import * as ToggleGroup from "#lib/components/ui/toggle-group/index.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import * as InputGroup from "#lib/components/ui/input-group/index.js";
  import * as Item from "#lib/components/ui/item/index.js";
  import { EmptyState } from "#lib/components/shared/index.js";
  import ChevronRight from "@lucide/svelte/icons/chevron-right";
  import Search from "@lucide/svelte/icons/search";
  import PersonStaffPanel from "#lib/components/teams/PersonStaffPanel.svelte";
  import TeamSiteTerms from "#lib/components/teams/TeamSiteTerms.svelte";
  import { plural } from "#lib/utils/plural.js";
  import { RULE_OWNER_APPROVES, RULE_TEAM_TRUSTED } from "#lib/teams/site-staff.svelte.js";
  import type { TeamGroup, TeamSiteAccess } from "@nocturne/api-client";

  interface Props {
    teamId: string;
    sites: TeamSiteAccess[];
    groups: TeamGroup[];
    onInvite: () => void;
  }

  let { teamId, sites, groups, onInvite }: Props = $props();

  const FILTERS = ["all", "waiting", "ended"] as const;
  type Filter = (typeof FILTERS)[number];

  /** From this many people the list offers a search. */
  const SEARCH_FROM = 11;

  const headingId = $props.id();

  let query = $state("");
  let filter = $state<Filter>("all");
  let openId = $state<string | null>(null);

  const waiting = $derived(sites.filter((s) => !s.hasEnded && (s.pendingStaffCount ?? 0) > 0));
  const ended = $derived(sites.filter((s) => s.hasEnded));
  const filtered = $derived(filter === "waiting" ? waiting : filter === "ended" ? ended : sites);
  const shown = $derived(
    query.trim() === ""
      ? filtered
      : filtered.filter((s) =>
          (s.displayName ?? "").toLocaleLowerCase().includes(query.trim().toLocaleLowerCase())
        )
  );
  const groupsOf = $derived(
    new Map(
      sites.map((s) => [
        s.tenantId ?? "",
        groups
          .filter((g) => (g.people ?? []).some((p) => p.tenantId === s.tenantId))
          .map((g) => g.name ?? ""),
      ])
    )
  );
  const openSite = $derived(sites.find((s) => s.tenantId === openId));

  let returnFocus: HTMLElement | null = null;

  function open(site: TeamSiteAccess, trigger: HTMLElement) {
    returnFocus = trigger;
    openId = site.tenantId ?? null;
  }
</script>

<section class="space-y-3" aria-labelledby={headingId}>
  <div class="flex flex-wrap items-center justify-between gap-2">
    <h2 id={headingId} class="text-lg font-semibold">People</h2>
    <div class="flex w-full flex-wrap items-center gap-2 @md:w-auto">
      {#if waiting.length > 0 || ended.length > 0}
        <ToggleGroup.Root
          type="single"
          variant="segmented"
          size="sm"
          value={filter}
          onValueChange={(value) => {
            const next = FILTERS.find((f) => f === value);
            if (next) filter = next;
          }}
          aria-label="Which people to show"
        >
          <ToggleGroup.Item value="all">All {sites.length}</ToggleGroup.Item>
          <ToggleGroup.Item value="waiting">Waiting {waiting.length}</ToggleGroup.Item>
          <ToggleGroup.Item value="ended">Ended {ended.length}</ToggleGroup.Item>
        </ToggleGroup.Root>
      {/if}
      {#if sites.length >= SEARCH_FROM}
        <InputGroup.Root class="w-full @md:w-56">
          <InputGroup.Addon>
            <Search aria-hidden="true" />
          </InputGroup.Addon>
          <InputGroup.Input
            type="search"
            bind:value={query}
            placeholder="Search people"
            aria-label="Search people"
          />
        </InputGroup.Root>
      {/if}
    </div>
  </div>
  <p class="text-sm text-muted-foreground">
    Each person's site gave the team access, and decides which of its staff can see them.
  </p>
  {#if sites.length === 0}
    <EmptyState
      variant="dashed"
      art="people-group"
      size="compact"
      title="No person has given this team access"
      headingLevel={3}
      body="Send an access link to the person who owns a site, for example the parents of a child."
    >
      {#snippet action()}
        <Button variant="outline" onclick={onInvite}>Make an access link</Button>
      {/snippet}
    </EmptyState>
  {:else if shown.length === 0}
    <p class="text-sm text-muted-foreground">No person matches.</p>
  {:else}
    <Card.Root size="flush">
      <ul class="divide-y">
        {#each shown as site (site.tenantId)}
          {@const pending = site.pendingStaffCount ?? 0}
          {@const declined = site.declinedStaffCount ?? 0}
          {@const siteGroups = groupsOf.get(site.tenantId ?? "") ?? []}
          <li>
            <Item.Root
              variant="row"
              size="flush"
              aria-haspopup="dialog"
              onclick={(e) => open(site, e.currentTarget)}
            >
              <span class="min-w-0 flex-1 space-y-0.5">
                <span class="flex flex-wrap items-center gap-2">
                  <span class="truncate font-medium">{site.displayName}</span>
                  {#if site.hasEnded}
                    <Badge variant="outline" size="sm">Access ended</Badge>
                  {/if}
                </span>
                <span class="block text-sm text-muted-foreground"><TeamSiteTerms {site} /></span>
                {#if !site.hasEnded}
                  <span class="block text-sm text-muted-foreground">
                    {#if site.staffRule === RULE_OWNER_APPROVES}
                      An owner approves each staff member.
                    {:else if site.staffRule === RULE_TEAM_TRUSTED}
                      Trusts the whole team.
                    {:else}
                      The team decides which staff can see this person.
                    {/if}
                    {#if pending > 0}
                      {plural(pending, [
                        "# staff member waits for approval.",
                        "# staff members wait for approval.",
                      ])}
                    {/if}
                    {#if declined > 0}
                      {plural(declined, [
                        "The site declined # staff member.",
                        "The site declined # staff members.",
                      ])}
                    {/if}
                  </span>
                {/if}
                {#if siteGroups.length > 0}
                  <span class="flex flex-wrap gap-1 pt-1">
                    {#each siteGroups as name (name)}
                      <Badge variant="secondary" size="sm">{name}</Badge>
                    {/each}
                  </span>
                {/if}
              </span>
              <ChevronRight class="size-4 shrink-0 text-muted-foreground" aria-hidden="true" />
            </Item.Root>
          </li>
        {/each}
      </ul>
    </Card.Root>
  {/if}
</section>

<Sheet.Root
  open={openSite !== undefined}
  onOpenChange={(next) => {
    if (!next) openId = null;
  }}
>
  <Sheet.Content
    side="right"
    class="w-full gap-0 overflow-y-auto sm:max-w-md"
    onCloseAutoFocus={(event) => {
      event.preventDefault();
      returnFocus?.focus();
    }}
  >
    {#if openSite}
      <PersonStaffPanel {teamId} site={openSite} />
    {/if}
  </Sheet.Content>
</Sheet.Root>
