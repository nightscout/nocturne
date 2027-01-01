<script lang="ts">
  import { goto } from "$app/navigation";
  import { resolve } from "$app/paths";
  import { isHandedOffSession } from "#lib/components/auth/handed-off-session.js";
  import Check from "@lucide/svelte/icons/check";
  import TriangleAlert from "@lucide/svelte/icons/triangle-alert";
  import * as Alert from "#lib/components/ui/alert/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { FormError } from "#lib/forms/index.js";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import SignInGate from "#lib/components/auth/SignInGate.svelte";
  import CreateInviteCard from "#lib/components/members/CreateInviteCard.svelte";
  import GuestLinksSection from "#lib/components/members/GuestLinksSection.svelte";
  import PublicAccessCard from "#lib/components/members/PublicAccessCard.svelte";
  import { ReadFailed, ReadPending } from "#lib/components/shared/index.js";
  import { getRoles } from "#lib/api/generated/roles.generated.remote.js";
  import {
    getSetupHub,
    setSetupHubItemState,
  } from "#lib/api/generated/setupHubs.generated.remote.js";
  import { getPatientRelationship } from "#lib/api/generated/tenantSettings.generated.remote.js";
  import {
    PatientRelationship,
    RoleAccessLevel,
    SetupHubItemKey,
    SetupHubItemState,
  } from "#lib/api/index.js";
  import { patientVoice } from "#lib/onboarding/patient-voice.svelte.js";
  import { guidePlan } from "#lib/setup-plan/guide-plan.svelte.js";
  import PlanBadge from "#lib/setup-plan/PlanBadge.svelte";
  import { plannedAudiences } from "#lib/setup-plan/plan-meaning.svelte.js";
  import {
    familyRoleChoices,
    handoverRoleChoices,
    schoolRoleChoices,
    sharingAudiences,
    sharingQuestion,
    type SharingAudience,
    type SharingAudienceId,
  } from "./audiences.svelte";

  const handedOff = $derived(isHandedOffSession());
  const hubQuery = getSetupHub();
  const relationshipQuery = getPatientRelationship();
  const rolesQuery = getRoles();

  const voice = $derived(patientVoice(relationshipQuery.current));
  const audiences = $derived(sharingAudiences(voice));
  const roleChoices = $derived(familyRoleChoices(rolesQuery.current ?? []));
  const readOnlyRoles = $derived(
    (rolesQuery.current ?? []).filter(
      (r) => r.canGrant && r.accessLevel === RoleAccessLevel.ReadOnly
    )
  );
  const handingOver = $derived(
    relationshipQuery.current?.relationship === PatientRelationship.Helper &&
      hubQuery.current?.handover?.callerIsHelper === true
  );
  const ownerChoices = $derived(handoverRoleChoices(rolesQuery.current ?? []));
  const itemState = $derived(
    hubQuery.current?.items?.find((i) => i.key === SetupHubItemKey.Sharing)?.state
  );

  /** Null until the person changes what their plan selected. */
  let picked = $state<SharingAudienceId[] | null>(null);
  const planned = $derived(plannedAudiences(guidePlan.accepted));
  const chosen = $derived(picked ?? planned);
  let error = $state<string | undefined>(undefined);
  let keeping = $state(false);
  let handoverInvited = $state(false);

  function toggle(audience: SharingAudience) {
    if (chosen.includes(audience.id)) {
      picked = chosen.filter((id) => id !== audience.id);
      return;
    }
    const exclusiveIds = audiences.filter((a) => a.exclusive).map((a) => a.id);
    picked = audience.exclusive
      ? [audience.id]
      : [...chosen.filter((id) => !exclusiveIds.includes(id)), audience.id];
  }

  const close = (id: SharingAudienceId) => (picked = chosen.filter((c) => c !== id));

  /** The item is done by what was just created, which only a fresh read of the hub reports. */
  const shared = () => void hubQuery.refresh();

  function handoverCreated() {
    handoverInvited = true;
    shared();
  }

  async function keepItToMe() {
    keeping = true;
    error = undefined;
    try {
      if (itemState !== SetupHubItemState.Done && itemState !== SetupHubItemState.NotForMe) {
        await setSetupHubItemState({
          key: SetupHubItemKey.Sharing,
          request: { state: SetupHubItemState.NotForMe },
        });
      }
      await goto(resolve("setup"));
    } catch (err) {
      error = describeSubmitError(err, "We could not save that.");
    } finally {
      keeping = false;
    }
  }
</script>

{#if handingOver}
  <div class="flex flex-col gap-6" data-testid="sharing-handover">
    <div class="flex flex-col gap-1">
      <h2 class="text-lg font-semibold">Hand it over</h2>
      <p class="text-sm text-muted-foreground">
        Make a link for the person who will own Nocturne. When they accept the link, Nocturne is
        theirs. Then they can choose who it is for and where alerts go.
      </p>
    </div>

    {#if handedOff}
      <SignInGate reason="Sign in again to make an invite link." />
    {:else if ownerChoices.length}
      <CreateInviteCard
        roles={rolesQuery.current ?? []}
        roleChoices={ownerChoices}
        singleUseOnly
        offerHistoryLimit={false}
        onCreated={handoverCreated}
        onCancel={() => goto(resolve("setup"))}
      />
    {/if}

    <Alert.Root variant="warning">
      <TriangleAlert class="h-4 w-4" />
      <Alert.Description>
        They can do everything you can do, including remove you.
      </Alert.Description>
    </Alert.Root>

    {#if handoverInvited && itemState !== SetupHubItemState.Done}
      <p class="text-sm text-muted-foreground" data-testid="sharing-handover-waiting">
        Waiting for them to accept.
      </p>
    {/if}
  </div>
{:else}
  <div class="flex flex-col gap-6">
    <div class="flex flex-col gap-1">
      <h2 class="text-lg font-semibold" id="sharing-question">{sharingQuestion(voice)}</h2>
      <p class="text-sm text-muted-foreground">
        Choose as many as you like. Each one you choose opens below.
      </p>
    </div>

    <div class="grid gap-3 @lg:grid-cols-2" role="group" aria-labelledby="sharing-question">
      {#each audiences as audience (audience.id)}
        {@const on = chosen.includes(audience.id)}
        <button
          type="button"
          aria-pressed={on}
          data-testid="sharing-audience-{audience.id}"
          class="relative flex items-start gap-3 rounded-lg border-2 p-4 text-left focus-visible:outline-hidden transition-colors hover:bg-accent/50 focus-visible:border-ring focus-visible:ring-2 focus-visible:ring-ring {on
            ? 'border-primary bg-accent/30'
            : 'border-border'}"
          onclick={() => toggle(audience)}
        >
          <span
            class="flex h-9 w-9 shrink-0 items-center justify-center rounded-lg {on
              ? 'bg-primary/15 text-primary'
              : 'bg-muted text-muted-foreground'}"
          >
            <audience.icon class="h-4 w-4" />
          </span>
          <span class="flex min-w-0 flex-1 flex-col gap-1 pr-6">
            <span class="text-sm font-medium">{audience.title}</span>
            <span class="text-xs leading-relaxed text-muted-foreground">
              {audience.description}
            </span>
            {#if planned.includes(audience.id)}<PlanBadge />{/if}
          </span>
          {#if on}
            <Check class="absolute right-3 top-3 h-4 w-4 text-primary" />
          {/if}
        </button>
      {/each}
    </div>

    {#each audiences.filter((a) => chosen.includes(a.id)) as audience (audience.id)}
      <section
        class="flex flex-col gap-3"
        aria-label={audience.title}
        data-testid="sharing-flow-{audience.id}"
      >
        {#if (audience.id === "family" || audience.id === "school") && handedOff}
          <SignInGate reason="Sign in again to make an invite link." />
        {:else if
          (audience.id === "family" || audience.id === "school") && rolesQuery.current === undefined
        }
          {#if rolesQuery.error}
            <ReadFailed compact message="Could not load the roles." query={rolesQuery} />
          {:else}
            <ReadPending />
          {/if}
        {:else if audience.id === "family"}
          <CreateInviteCard
            roles={rolesQuery.current ?? []}
            {roleChoices}
            onCreated={shared}
            onCancel={() => close("family")}
          />
        {:else if audience.id === "school" && readOnlyRoles.length === 0}
          <p
            class="text-sm leading-relaxed text-muted-foreground"
            data-testid="sharing-school-no-role"
          >
            You have no role to give that only reads data. Create one on the Sharing & privacy page
            of the site settings, and then make the invite there.
          </p>
        {:else if audience.id === "school"}
          <p class="text-sm leading-relaxed text-muted-foreground">
            Make one invite for each person. If they need access for one school term, set the day in
            "Access ends". A school nurse who also logs insulin or carbs needs more access. For the
            nurse, use "Family or carers" and select "Can see and log treatments".
          </p>
          <CreateInviteCard
            roles={readOnlyRoles}
            roleChoices={schoolRoleChoices(readOnlyRoles)}
            rolesOnly
            singleUseOnly
            onCreated={shared}
            onCancel={() => close("school")}
          />
        {:else if audience.id === "temporary"}
          <GuestLinksSection signInRequired={handedOff} onCreated={shared} />
        {:else if audience.id === "public"}
          <p class="text-sm leading-relaxed text-muted-foreground">
            The link stays off until you turn it on. Once it is on, the card spells out exactly what
            the link shows, and it shows only the last 24 hours unless you choose all history.
            Anyone who gets hold of the link can open it, so send it only to people you trust.
          </p>
          <PublicAccessCard signInRequired={handedOff} onEnabled={shared} />
        {:else if audience.id === "just-me"}
          <div
            class="flex flex-wrap items-center justify-between gap-3 rounded-lg border bg-muted/30 p-4"
          >
            <p class="text-sm text-muted-foreground">
              Nothing is shared until you choose to. You can share any time from Settings.
            </p>
            <div class="flex items-center gap-3">
              <FormError issues={error} />
              <Button disabled={keeping} onclick={keepItToMe} data-testid="sharing-keep-to-me">
                Keep it to just me
              </Button>
            </div>
          </div>
        {/if}
      </section>
    {/each}
  </div>
{/if}
