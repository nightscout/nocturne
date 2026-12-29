<script lang="ts">
  import { resolve } from "$app/paths";
  import { page } from "$app/state";
  import Users from "@lucide/svelte/icons/users";
  import * as Card from "#lib/components/ui/card/index.js";
  import * as RadioGroup from "#lib/components/ui/radio-group/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { FormError } from "#lib/forms/index.js";
  import { describeSubmitError, errorStatus } from "#lib/forms/submit-error.js";
  import { CannotChangeNote } from "#lib/components/shared/index.js";
  import { satisfiesScope } from "#lib/authorization/scopes.js";
  import { bgRange } from "#lib/utils/formatting.js";
  import { targetGroupDescription, targetGroupLabel } from "#lib/utils/target-group-text.svelte.js";
  import type { ClinicalTargets, DiabetesPopulation } from "@nocturne/api-client";
  import {
    getTargetGroup,
    setTargetGroup,
  } from "#lib/api/generated/patientRecords.generated.remote.js";
  import { editProfile, getProfileSummary } from "#lib/api/generated/profiles.generated.remote.js";

  interface Props {
    explainReadOnly?: boolean;
  }

  let { explainReadOnly = false }: Props = $props();

  const canWrite = $derived(
    satisfiesScope(page.data.effectivePermissions ?? [], "therapy.readwrite")
  );

  /** The default profile, whose target range the offer writes. */
  const profiles = getProfileSummary(undefined);
  const defaultProfile = $derived.by(() => {
    const name = profiles.current?.defaultProfileName;
    if (name == null) return undefined;
    return profiles.current?.therapySettings?.find((ts) => ts.profileName === name);
  });
  const profileName = $derived(defaultProfile?.profileName ?? undefined);
  const origin = $derived(profiles.current?.origins?.find((o) => o.profileName === profileName));
  const shownName = $derived(origin?.displayName ?? profileName);
  /** The profile was not entered here, so its target range does not change here. */
  const readOnly = $derived(origin?.isEditable !== true);

  const setting = getTargetGroup();
  const group = $derived(setting.current?.group ?? setting.current?.default);
  const choices = $derived(setting.current?.choices ?? []);
  const inForce = $derived(choices.find((choice) => choice.group === group));

  let saving = $state(false);
  let error = $state<string | undefined>(undefined);
  /** The group picked here, whose consensus range the card offers until the person takes it. */
  let picked = $state<DiabetesPopulation | undefined>(undefined);
  const offered = $derived(
    picked === undefined ? undefined : choices.find((choice) => choice.group === picked)?.targets
  );

  async function choose(value: string) {
    const chosen = choices.find((choice) => String(choice.group) === value)?.group;
    if (chosen === undefined || chosen === group) return;
    saving = true;
    error = undefined;
    try {
      await setTargetGroup({ group: chosen });
      picked = chosen;
    } catch (err) {
      error = describeSubmitError(err, "We could not save the target group.");
    } finally {
      saving = false;
    }
  }

  async function useConsensusRange() {
    const low = offered?.targetLow;
    const high = offered?.targetHigh;
    if (low == null || high == null || defaultProfile?.id === undefined) return;
    saving = true;
    error = undefined;
    try {
      await editProfile({
        profileName: defaultProfile.profileName ?? "",
        versionId: defaultProfile.id,
        glucoseUnits: "mg/dl",
        targetRange: [{ time: "00:00", low, high }],
      });
      picked = undefined;
    } catch (err) {
      if (errorStatus(err) === 409) await profiles.refresh().catch(() => {});
      error = describeSubmitError(err, "We could not save the target range.");
    } finally {
      saving = false;
    }
  }
</script>

{#snippet texts(group: DiabetesPopulation, targets: ClinicalTargets | undefined)}
  <span class="text-sm font-medium">
    {targetGroupLabel(group)}
  </span>
  {#if targets}
    <span class="text-sm text-muted-foreground">
      {targetGroupDescription(targets)}
    </span>
  {/if}
{/snippet}

<Card.Root id="target-group">
  <Card.Header>
    <div class="flex items-center gap-2">
      <Users class="h-5 w-5 text-muted-foreground" />
      <Card.Title>Target group</Card.Title>
    </div>
    <Card.Description>
      The target group sets the consensus targets for the People review, its flags, the report
      figures and the statistics. The AGP report keeps the standard ranges. Your own target range
      changes only if you use the consensus range.
    </Card.Description>
  </Card.Header>
  <Card.Content class="space-y-4">
    {#if !canWrite && explainReadOnly}
      <CannotChangeNote of="card" />
    {/if}
    {#if canWrite}
      <RadioGroup.Root
        class="grid gap-2 @3xl:grid-cols-2"
        aria-label="Target group"
        value={group === undefined ? undefined : String(group)}
        disabled={saving}
        onValueChange={choose}
      >
        {#each choices as choice (choice.group)}
          {#if choice.group !== undefined}
            <RadioGroup.Card value={String(choice.group)} data-testid="target-group-{choice.group}">
              {@render texts(choice.group, choice.targets)}
            </RadioGroup.Card>
          {/if}
        {/each}
      </RadioGroup.Root>
    {:else if inForce?.group !== undefined}
      <p class="flex flex-col gap-1" data-testid="target-group-in-force">
        {@render texts(inForce.group, inForce.targets)}
      </p>
    {/if}

    {#if offered?.targetLow != null && offered?.targetHigh != null}
      <div class="flex flex-wrap items-center gap-3" data-testid="target-group-suggestion">
        <p class="text-sm">
          The consensus range for this group is {bgRange(offered.targetLow, offered.targetHigh)}.
        </p>
        {#if profileName !== undefined}
          <Button
            variant="outline"
            size="sm"
            disabled={saving || readOnly}
            onclick={useConsensusRange}
          >
            Use the consensus range
          </Button>
          <p class="basis-full text-xs text-muted-foreground">
            {#if readOnly}
              Your default profile, “{shownName}”, was not entered in Nocturne, so its target range
              cannot change here. Change it in the app that manages the profile, or
              <a
                class="underline underline-offset-2"
                href={resolve("/(authenticated)/settings/profile")}
              >
                copy the profile
              </a>.
            {:else}
              This range becomes the target range of your default profile, “{shownName}”, from now.
              An app that imports its settings from Nocturne can dose with it.
            {/if}
          </p>
        {:else if profiles.current?.therapySettings?.length === 0}
          <p class="basis-full text-xs text-muted-foreground">
            You have no profile, so there is no target range to change.
          </p>
        {:else if profiles.current || profiles.error}
          <p class="basis-full text-xs text-muted-foreground">
            We could not find your default profile, so its target range cannot change here.
          </p>
        {/if}
      </div>
    {/if}
    <FormError issues={error} />
  </Card.Content>
</Card.Root>
