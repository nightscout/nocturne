<!--
  Every link a manager makes from a team's page: first the kind, then only that kind's fields, then
  the link itself, which the API shows once. Closing before the link is copied asks first.
-->
<script lang="ts">
  import { tick } from "svelte";
  import * as Collapsible from "#lib/components/ui/collapsible/index.js";
  import * as Dialog from "#lib/components/ui/dialog/index.js";
  import * as RadioGroup from "#lib/components/ui/radio-group/index.js";
  import * as Select from "#lib/components/ui/select/index.js";
  import * as ToggleGroup from "#lib/components/ui/toggle-group/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import ChevronDown from "@lucide/svelte/icons/chevron-down";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import CopyButton from "#lib/components/members/CopyButton.svelte";
  import AccessEndField from "#lib/components/members/AccessEndField.svelte";
  import LimitTo24HoursField from "#lib/components/teams/LimitTo24HoursField.svelte";
  import RoleSummary from "#lib/components/members/RoleSummary.svelte";
  import { roleSummary } from "#lib/components/members/role-summary.svelte.js";
  import PermissionList from "#lib/components/teams/PermissionList.svelte";
  import StaffNarrowingFields, {
    NO_CEILING,
    ceilingSlug,
  } from "#lib/components/teams/StaffNarrowingFields.svelte";
  import { accessEndInstant, isAccessEndChoiceValid } from "#lib/components/members/access-end.js";
  import {
    createAccessLink,
    createManagerInvite,
    createStaffInvite,
  } from "#lib/api/generated/teams.generated.remote.js";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import { Now } from "#lib/hooks/now.svelte.js";
  import {
    accessLinkLabelMaxLength,
    inviteLabelMaxLength,
    staffInviteLabelMaxLength,
  } from "#lib/teams/limits.js";
  import { linkExpiryOptions } from "#lib/teams/link-expiry.svelte.js";
  import { teamProblemMessages } from "#lib/teams/problem-messages.svelte.js";
  import type { InviteKind } from "#lib/teams/team-page.svelte.js";
  import type { TeamSuggestableRole } from "@nocturne/api-client";

  interface Props {
    open: boolean;
    teamId: string;
    roles: TeamSuggestableRole[];
    /** The team's staff see only the people in their groups. */
    narrowsToGroups: boolean;
    /** The kind chosen as the dialog opens. */
    kind: InviteKind;
    /** Opens on the kind's fields rather than the choice of kind. */
    direct: boolean;
  }

  let { open = $bindable(false), teamId, roles, narrowsToGroups, kind, direct }: Props = $props();

  type Step = "kind" | "fields" | "ready";

  const now = new Now(60_000);
  const uid = $props.id();

  let step = $state<Step>("kind");
  let chosen = $state<InviteKind>("staff");
  let label = $state("");
  let expiresInDays = $state("7");
  let maxUses = $state("1");
  let ceiling = $state(NO_CEILING);
  let limitTo24Hours = $state(false);
  let endDay = $state("");
  let roleSlug = $state("");
  let making = $state(false);
  let makeError = $state<string | null>(null);
  let createdUrl = $state<string | null>(null);
  let copied = $state(false);
  let confirmingDiscard = $state(false);
  let copyArea = $state<HTMLElement | null>(null);

  const chosenRole = $derived(roles.find((r) => r.slug === roleSlug));
  const endIsOffered = $derived(isAccessEndChoiceValid(endDay, { now: now.current }));
  const canMake = $derived(
    !making && (chosen === "manager" || endIsOffered) && (chosen !== "access" || !!chosenRole)
  );

  const kinds = [
    {
      value: "staff" as const,
      label: "A staff member",
      description: "Works for the team. Sees the people who let them in.",
    },
    {
      value: "manager" as const,
      label: "A manager",
      description: "Runs the team: invites people and changes groups. Sees no one's data.",
    },
    {
      value: "access" as const,
      label: "A person who gives the team access",
      description:
        "Opens the link and chooses a site to give the team access to, for example the parents of a child.",
    },
  ];

  const titles: Record<InviteKind, string> = {
    staff: "Make a staff link",
    manager: "Make a manager link",
    access: "Make an access link",
  };

  function reset() {
    step = direct ? "fields" : "kind";
    chosen = kind;
    label = "";
    expiresInDays = "7";
    maxUses = "1";
    ceiling = NO_CEILING;
    limitTo24Hours = false;
    endDay = "";
    roleSlug = "";
    makeError = null;
    createdUrl = null;
    copied = false;
    confirmingDiscard = false;
  }

  let wasOpen = false;
  $effect.pre(() => {
    if (open && !wasOpen) reset();
    wasOpen = open;
  });

  function requestClose() {
    if (step === "ready" && !copied) {
      confirmingDiscard = true;
      return;
    }
    open = false;
  }

  async function make() {
    if (!canMake) return;
    making = true;
    makeError = null;
    const labelValue = label.trim() || undefined;
    const end = endDay === "" ? undefined : accessEndInstant(endDay);
    try {
      if (chosen === "staff") {
        const result = await createStaffInvite({
          teamId,
          request: {
            label: labelValue,
            roleCeilingSlug: ceilingSlug(ceiling),
            limitTo24Hours,
            staffEndsAt: end,
            expiresInDays: Number(expiresInDays),
            maxUses: Number(maxUses),
          },
        });
        createdUrl = result.inviteUrl ?? null;
      } else if (chosen === "manager") {
        const result = await createManagerInvite({
          teamId,
          request: { label: labelValue, expiresInDays: Number(expiresInDays), maxUses: 1 },
        });
        createdUrl = result.inviteUrl ?? null;
      } else {
        const result = await createAccessLink({
          teamId,
          request: {
            label: labelValue,
            roleSlug: chosenRole?.slug ?? "",
            limitTo24Hours,
            accessEndsAt: end,
            expiresInDays: Number(expiresInDays),
          },
        });
        createdUrl = result.linkUrl ?? null;
      }
      step = "ready";
      await tick();
      copyArea?.querySelector<HTMLElement>("button")?.focus();
    } catch (err) {
      makeError = describeSubmitError(
        err,
        "Could not make the link. Try again.",
        teamProblemMessages()
      );
    } finally {
      making = false;
    }
  }
</script>

<Dialog.Root bind:open={() => open, (next) => (next ? (open = true) : requestClose())}>
  <Dialog.Content
    class="max-h-[calc(100dvh-2rem)] overflow-y-auto sm:max-w-lg"
    data-testid="invite-dialog"
  >
    {#if step === "kind"}
      <Dialog.Header>
        <Dialog.Title>Invite</Dialog.Title>
        <Dialog.Description>Each link is for one kind of person.</Dialog.Description>
      </Dialog.Header>
      <form
        class="space-y-5"
        onsubmit={(e) => {
          e.preventDefault();
          step = "fields";
        }}
      >
        <RadioGroup.Root bind:value={chosen} aria-label="Who the link is for" class="gap-2">
          {#each kinds as option (option.value)}
            <RadioGroup.Card value={option.value}>
              <span class="text-sm font-medium">{option.label}</span>
              <span class="text-xs text-muted-foreground">{option.description}</span>
            </RadioGroup.Card>
          {/each}
        </RadioGroup.Root>
        <Dialog.Footer>
          <Button type="button" variant="ghost" onclick={requestClose}>Cancel</Button>
          <Button type="submit">Next</Button>
        </Dialog.Footer>
      </form>
    {:else if step === "fields"}
      <Dialog.Header>
        <Dialog.Title>{titles[chosen]}</Dialog.Title>
        <Dialog.Description>
          {#if chosen === "manager"}
            One person can use the link.
          {:else if chosen === "access"}
            The person opens the link and chooses the site to give the team access to.
          {:else if narrowsToGroups}
            A new staff member sees no one through the team until you add them to a group.
          {:else}
            A new staff member sees each person whose site lets them in.
          {/if}
          A link stops working when the manager who made it leaves the team.
        </Dialog.Description>
      </Dialog.Header>
      <form
        class="space-y-5"
        novalidate
        onsubmit={(e) => {
          e.preventDefault();
          void make();
        }}
      >
        <div class="space-y-2">
          <Label for={`${uid}-label`}>Label (optional)</Label>
          <Input
            id={`${uid}-label`}
            bind:value={label}
            maxlength={
              chosen === "staff"
                ? staffInviteLabelMaxLength
                : chosen === "access"
                  ? accessLinkLabelMaxLength
                  : inviteLabelMaxLength
            }
            placeholder={
              chosen === "access"
                ? "For example, the name of the person who owns the site"
                : "For example, the name of the person"
            }
            autocomplete="off"
          />
        </div>

        {#if chosen === "staff"}
          <StaffNarrowingFields
            id={`${uid}-staff`}
            {roles}
            bind:ceiling
            bind:limitTo24Hours
            bind:endDay
            now={now.current}
            disabled={making}
          />
          <div class="space-y-2">
            <Label id={`${uid}-uses-label`}>Number of people who can use the link</Label>
            <ToggleGroup.Root
              type="single"
              variant="segmented"
              size="sm"
              value={maxUses}
              onValueChange={(value) => value && (maxUses = value)}
              aria-labelledby={`${uid}-uses-label`}
            >
              <ToggleGroup.Item value="1">1 person</ToggleGroup.Item>
              <ToggleGroup.Item value="10">10 people</ToggleGroup.Item>
              <ToggleGroup.Item value="50">50 people</ToggleGroup.Item>
            </ToggleGroup.Root>
          </div>
        {:else if chosen === "access"}
          <div class="space-y-2">
            <Label for={`${uid}-role`}>Role that the link suggests</Label>
            <Select.Root type="single" bind:value={roleSlug}>
              <Select.Trigger id={`${uid}-role`} class="w-full @md:w-72">
                {chosenRole?.name ?? "Choose a role"}
              </Select.Trigger>
              <Select.Content>
                {#each roles as role (role.slug)}
                  <Select.Item value={role.slug ?? ""} label={role.name ?? ""} />
                {/each}
              </Select.Content>
            </Select.Root>
            {#if chosenRole}
              {@const summary = roleSummary(chosenRole)}
              <Collapsible.Root>
                <Collapsible.Trigger>
                  {#snippet child({ props }: { props: Record<string, unknown> })}
                    <Button {...props} variant="subtle" size="inline-xs" class="group">
                      {summary
                        ? "What the team can see with this role"
                        : "What the team can see and change with this role"}
                      <ChevronDown
                        aria-hidden="true"
                        class="transition-transform group-data-[state=open]:rotate-180"
                      />
                    </Button>
                  {/snippet}
                </Collapsible.Trigger>
                <Collapsible.Content class="pt-2">
                  {#if summary}
                    <RoleSummary {summary} />
                  {:else}
                    <PermissionList permissions={chosenRole.permissions ?? []} />
                  {/if}
                </Collapsible.Content>
              </Collapsible.Root>
            {:else}
              <p class="text-xs text-muted-foreground">Choose a role to make the link.</p>
            {/if}
          </div>
          <LimitTo24HoursField
            id={`${uid}-access-limit`}
            bind:checked={limitTo24Hours}
            help="The team can see only the most recent 24 hours of data."
          />
          <AccessEndField
            id={`${uid}-access-end`}
            bind:value={endDay}
            now={now.current}
            label="Latest end of the access (optional)"
          />
        {/if}

        <div class="space-y-2">
          <Label id={`${uid}-expiry-label`}>The link stops working after</Label>
          <ToggleGroup.Root
            type="single"
            variant="segmented"
            size="sm"
            value={expiresInDays}
            onValueChange={(value) => value && (expiresInDays = value)}
            aria-labelledby={`${uid}-expiry-label`}
          >
            {#each linkExpiryOptions() as [value, text] (value)}
              <ToggleGroup.Item {value}>{text}</ToggleGroup.Item>
            {/each}
          </ToggleGroup.Root>
        </div>

        {#if makeError}
          <p class="text-sm text-destructive" role="alert">{makeError}</p>
        {/if}

        <Dialog.Footer>
          {#if direct}
            <Button type="button" variant="ghost" onclick={requestClose}>Cancel</Button>
          {:else}
            <Button type="button" variant="ghost" onclick={() => (step = "kind")}>Back</Button>
          {/if}
          <Button type="submit" disabled={!canMake}>
            {#if making}
              <Loader2 class="animate-spin" aria-hidden="true" />
            {/if}
            Make link
          </Button>
        </Dialog.Footer>
      </form>
    {:else}
      <Dialog.Header>
        <Dialog.Title>Your link is ready</Dialog.Title>
        <Dialog.Description>
          We show this link one time only. Copy it now, then send it to the person.
        </Dialog.Description>
      </Dialog.Header>
      <div class="flex items-center gap-2" bind:this={copyArea}>
        <CopyButton
          text={createdUrl ?? ""}
          label="Copy the link"
          oncopied={() => (copied = true)}
        />
        <Input
          readonly
          value={createdUrl ?? ""}
          class="font-mono"
          size="sm"
          aria-label="The link"
        />
      </div>
      {#if confirmingDiscard}
        <div class="space-y-3" role="alert">
          <p class="text-sm">
            You did not copy the link. If you close this window, you cannot see the link again.
          </p>
          <div class="flex flex-wrap justify-end gap-2">
            <Button variant="ghost" onclick={() => (confirmingDiscard = false)}>Go back</Button>
            <Button variant="outline-destructive" onclick={() => (open = false)}>
              Close without the link
            </Button>
          </div>
        </div>
      {:else}
        <Dialog.Footer>
          <Button onclick={requestClose}>Done</Button>
        </Dialog.Footer>
      {/if}
    {/if}
  </Dialog.Content>
</Dialog.Root>
