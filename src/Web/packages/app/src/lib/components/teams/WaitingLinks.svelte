<!--
  The links of a team that still work, one row each, under the roster they add to. A link more than one
  person can still use asks before it is revoked; a single-use link is revoked at once, since another is
  quick to make.
-->
<script lang="ts">
  import { tick } from "svelte";
  import * as Card from "#lib/components/ui/card/index.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { ConfirmDialog } from "#lib/components/ui/confirm-dialog/index.js";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import StaffNarrowing from "#lib/components/teams/StaffNarrowing.svelte";
  import {
    revokeAccessLink,
    revokeManagerInvite,
    revokeStaffInvite,
  } from "#lib/api/generated/teams.generated.remote.js";
  import { accessEndDate } from "#lib/components/members/access-end.js";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import { Now } from "#lib/hooks/now.svelte.js";
  import { formatMediumDate, formatMediumDateTime, relativeTime } from "#lib/utils/formatting.js";
  import { teamProblemMessages } from "#lib/teams/problem-messages.svelte.js";
  import { plural } from "#lib/utils/plural.js";
  import type {
    TeamAccessLinkSummary,
    TeamManagerInvite,
    TeamStaffInviteSummary,
    TeamSuggestableRole,
  } from "@nocturne/api-client";

  interface Props {
    teamId: string;
    managerInvites?: TeamManagerInvite[];
    staffInvites?: TeamStaffInviteSummary[];
    accessLinks?: TeamAccessLinkSummary[];
    roles: TeamSuggestableRole[];
  }

  let { teamId, managerInvites = [], staffInvites = [], accessLinks = [], roles }: Props = $props();

  type Row =
    | { kind: "manager"; id: string; link: TeamManagerInvite }
    | { kind: "staff"; id: string; link: TeamStaffInviteSummary }
    | { kind: "access"; id: string; link: TeamAccessLinkSummary };

  const rows = $derived<Row[]>([
    ...managerInvites.map((link) => ({ kind: "manager" as const, id: link.id ?? "", link })),
    ...staffInvites.map((link) => ({ kind: "staff" as const, id: link.id ?? "", link })),
    ...accessLinks.map((link) => ({ kind: "access" as const, id: link.id ?? "", link })),
  ]);

  const kindLabels = { manager: "Manager link", staff: "Staff link", access: "Access link" };

  const now = new Now(60_000);
  const headingId = $props.id();

  let list = $state<HTMLUListElement | null>(null);
  let revokingId = $state<string | null>(null);
  let confirming = $state<Row | null>(null);
  let error = $state<string | null>(null);
  let announcement = $state("");

  function usesLeft(row: Row): number | null {
    const max = row.link.maxUses;
    return max == null ? null : max - (row.link.useCount ?? 0);
  }

  /** Whether more than one person can still use the link. */
  function sharedStill(row: Row): boolean {
    const left = usesLeft(row);
    return left === null || left > 1;
  }

  function roleName(slug: string | undefined): string | undefined {
    return roles.find((r) => r.slug === slug)?.name;
  }

  async function revoke(row: Row) {
    const index = rows.findIndex((r) => r.id === row.id);
    revokingId = row.id;
    error = null;
    announcement = "";
    try {
      if (row.kind === "manager") await revokeManagerInvite({ teamId, inviteId: row.id });
      else if (row.kind === "staff") await revokeStaffInvite({ teamId, inviteId: row.id });
      else await revokeAccessLink({ teamId, linkId: row.id });
      announcement = "Link revoked.";
    } catch (err) {
      error = describeSubmitError(
        err,
        "Could not revoke the link. Try again.",
        teamProblemMessages()
      );
    } finally {
      revokingId = null;
    }
    await tick();
    const buttons = list?.querySelectorAll<HTMLElement>("[data-revoke]") ?? [];
    const next = buttons[Math.min(index, buttons.length - 1)];
    (next ?? document.getElementById(headingId))?.focus();
  }
</script>

<section class="space-y-3" aria-labelledby={headingId}>
  <h2 id={headingId} tabindex="-1" class="text-lg font-semibold outline-none">Waiting</h2>
  <p class="sr-only" role="status">{announcement}</p>
  {#if error}
    <p class="text-sm text-destructive" role="alert">{error}</p>
  {/if}
  {#if rows.length === 0}
    <p class="text-sm text-muted-foreground">No link works now.</p>
  {:else}
    <Card.Root size="flush">
      <ul class="divide-y" bind:this={list}>
        {#each rows as row (row.id)}
          <li
            class="flex flex-col gap-2 px-4 py-3 @md:flex-row @md:items-center @md:justify-between @md:px-6"
          >
            <div class="min-w-0 space-y-0.5">
              <p class="flex flex-wrap items-center gap-2">
                <span class="truncate font-medium">{row.link.label ?? "No label"}</span>
                <Badge variant="secondary" size="sm">{kindLabels[row.kind]}</Badge>
              </p>
              {#if row.kind === "staff"}
                <p class="text-sm text-muted-foreground">
                  <StaffNarrowing narrowing={row.link.narrowing} {roles} />
                </p>
              {:else if row.kind === "access"}
                <p class="text-sm text-muted-foreground">
                  {#if roleName(row.link.suggestion?.roleSlug)}
                    Suggests the role {roleName(row.link.suggestion?.roleSlug)}
                  {:else}
                    Suggests a role that is no longer offered
                  {/if}
                  {#if row.link.suggestion?.limitTo24Hours}
                    · Only the last 24 hours
                  {/if}
                  {#if row.link.suggestion?.accessEndsAt}
                    · Access ends by
                    {formatMediumDate(accessEndDate(row.link.suggestion.accessEndsAt))}
                  {/if}
                </p>
              {/if}
              <p class="text-sm text-muted-foreground">
                {#if row.link.maxUses}
                  Used {row.link.useCount ?? 0} of {row.link.maxUses}
                {:else}
                  Used {row.link.useCount ?? 0}, no limit
                {/if}
                · Made by {row.link.createdByName}
                ·
                <time
                  datetime={row.link.expiresAt}
                  title={formatMediumDateTime(row.link.expiresAt)}
                >
                  Stops working {relativeTime(row.link.expiresAt, { now: now.current })}
                </time>
              </p>
            </div>
            <Button
              variant="ghost"
              size="touch-sm"
              class="shrink-0 self-start @md:self-center"
              data-revoke
              aria-label={
                row.link.label
                  ? `Revoke the link ${row.link.label}`
                  : "Revoke the link with no label"
              }
              disabled={revokingId !== null}
              onclick={() => (sharedStill(row) ? (confirming = row) : revoke(row))}
            >
              {#if revokingId === row.id}
                <Loader2 class="animate-spin" aria-hidden="true" />
              {/if}
              Revoke
            </Button>
          </li>
        {/each}
      </ul>
    </Card.Root>
  {/if}
</section>

<ConfirmDialog
  open={confirming !== null}
  onOpenChange={(next) => {
    if (!next) confirming = null;
  }}
  title="Revoke link"
  confirmLabel="Revoke link"
  destructive
  onConfirm={() => {
    const row = confirming;
    confirming = null;
    if (row) void revoke(row);
  }}
>
  {#snippet description()}
    {@const left = confirming ? usesLeft(confirming) : null}
    {#if confirming?.link.label}
      Revoke the link {confirming.link.label}?
    {:else}
      Revoke the link with no label?
    {/if}
    {#if left === null}
      No one else can use it.
    {:else}
      {plural(left, ["# more person can use it.", "# more people can use it."])}
    {/if}
    People who already used it keep their place.
  {/snippet}
</ConfirmDialog>
