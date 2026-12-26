<script lang="ts">
  import { invalidate } from "$app/navigation";
  import { page } from "$app/state";
  import { satisfiesScope } from "#lib/authorization/scopes.js";
  import { SHELL_DATA_KEY } from "#lib/constants/shell-data.js";
  import * as Card from "#lib/components/ui/card/index.js";
  import { FormActions } from "#lib/forms/index.js";
  import HeartPulse from "@lucide/svelte/icons/heart-pulse";
  import Cpu from "@lucide/svelte/icons/cpu";
  import Syringe from "@lucide/svelte/icons/syringe";
  import {
    PatientClinicalDetails,
    PatientClinicalForm,
    PatientDeviceManager,
    PatientInsulinManager,
  } from "#lib/components/patient/index.js";
  import type { ClinicalState } from "#lib/components/patient/index.js";
  import Globe from "@lucide/svelte/icons/globe";
  import Weight from "@lucide/svelte/icons/weight";
  import { CannotChangeNote } from "#lib/components/shared/index.js";
  import SettingsLinkCard from "#lib/components/settings/SettingsLinkCard.svelte";
  import CarbAbsorptionRateCard from "#lib/components/patient/CarbAbsorptionRateCard.svelte";
  import TargetGroupCard from "#lib/components/patient/TargetGroupCard.svelte";
  import type { SettingsLink } from "#lib/navigation/settings-navigation.svelte.js";

  const historyLinks: SettingsLink[] = [
    {
      title: "Timezone history",
      description: "Where you lived and traveled, for correct timestamps.",
      href: "/settings/timezone",
      icon: Globe,
    },
    {
      title: "Weight history",
      description: "Your recorded weights over time.",
      href: "/settings/weight",
      icon: Weight,
    },
  ];

  const granted = $derived(page.data.effectivePermissions ?? []);
  const canWriteTherapy = $derived(satisfiesScope(granted, "therapy.readwrite"));
  const canReadDevices = $derived(satisfiesScope(granted, "devices.read"));
  const canWriteDevices = $derived(satisfiesScope(granted, "devices.readwrite"));
  /** A reader who can change some cards is told in each card that they cannot. */
  const canWriteSome = $derived(canWriteTherapy || canWriteDevices);

  let clinicalState = $state<ClinicalState | undefined>(undefined);

  function handleState(state: ClinicalState) {
    clinicalState = state;
  }

  /** The shell holds the patient's time zone for the report pages. */
  const rereadShell = () => void invalidate(SHELL_DATA_KEY);
</script>

<svelte:head>
  <title>Patient record - Settings - Nocturne</title>
</svelte:head>

<div class="@container container mx-auto max-w-4xl p-3 @md:p-6 space-y-6">
  <div class="flex items-center gap-3">
    <div class="flex h-12 w-12 shrink-0 items-center justify-center rounded-xl bg-primary/10">
      <HeartPulse class="h-6 w-6 text-primary" />
    </div>
    <div>
      <h1 class="text-2xl font-bold tracking-tight">Patient record</h1>
      {#if canWriteTherapy && canWriteDevices}
        <p class="text-muted-foreground">Manage your clinical information, devices, and insulins</p>
      {/if}
    </div>
  </div>

  {#if !canWriteSome}
    <CannotChangeNote of="page" />
  {/if}

  <!-- Clinical Information -->
  <Card.Root>
    <Card.Header>
      <div class="flex items-center gap-2">
        <HeartPulse class="h-5 w-5 text-muted-foreground" />
        <Card.Title>Clinical information</Card.Title>
      </div>
      <Card.Description>Basic information about your diabetes management</Card.Description>
    </Card.Header>
    <Card.Content class="space-y-4">
      {#if canWriteTherapy}
        <PatientClinicalForm onstate={handleState} onsaved={rereadShell} />
      {:else}
        {#if canWriteSome}
          <CannotChangeNote of="card" />
        {/if}
        <PatientClinicalDetails />
      {/if}
    </Card.Content>
    {#if canWriteTherapy}
      <Card.Footer class="border-t pt-6">
        <FormActions
          class="w-full"
          formId="clinical-form"
          submitLabel="Save changes"
          form={clinicalState?.form}
          pending={!!clinicalState?.weight.saving}
          saved={clinicalState?.guard.saved}
          error={clinicalState?.guard.submitError}
          focusError
          disabled={
            !clinicalState?.record || (!clinicalState?.guard.dirty && !clinicalState?.weight.dirty)
          }
        />
      </Card.Footer>
    {/if}
  </Card.Root>

  <TargetGroupCard explainReadOnly={canWriteSome} />

  {#if canReadDevices}
    <!-- Devices -->
    <Card.Root>
      <Card.Header>
        <div class="flex items-center gap-2">
          <Cpu class="h-5 w-5 text-muted-foreground" />
          <Card.Title>Devices</Card.Title>
        </div>
        <Card.Description>Pumps, CGMs, meters, and other devices you use</Card.Description>
      </Card.Header>
      <Card.Content class="space-y-4">
        {#if canWriteSome && !canWriteDevices}
          <CannotChangeNote of="card" />
        {/if}
        <PatientDeviceManager variant="dialog" />
      </Card.Content>
    </Card.Root>
  {/if}

  <!-- Insulins -->
  <Card.Root>
    <Card.Header>
      <div class="flex items-center gap-2">
        <Syringe class="h-5 w-5 text-muted-foreground" />
        <Card.Title>Insulins</Card.Title>
      </div>
      <Card.Description>Insulin types and brands you use or have used</Card.Description>
    </Card.Header>
    <Card.Content class="space-y-4">
      {#if canWriteSome && !canWriteTherapy}
        <CannotChangeNote of="card" />
      {/if}
      <PatientInsulinManager variant="dialog" />
    </Card.Content>
  </Card.Root>

  <CarbAbsorptionRateCard explainReadOnly={canWriteSome} />

  {#each historyLinks as link (link.href)}
    <SettingsLinkCard {link} />
  {/each}
</div>
