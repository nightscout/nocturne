<script lang="ts">
  import { goto } from "$app/navigation";
  import { resolve } from "$app/paths";
  import {
    confirmAboutSetupItem,
    getSetupHub,
  } from "#lib/api/generated/setupHubs.generated.remote.js";
  import { getPatientRelationship } from "#lib/api/generated/tenantSettings.generated.remote.js";
  import { PatientClinicalForm, type ClinicalState } from "#lib/components/patient/index.js";
  import { FormActions } from "#lib/forms/index.js";
  import { patientVoice } from "#lib/onboarding/patient-voice.svelte.js";

  const relationshipQuery = getPatientRelationship();
  const voice = $derived(patientVoice(relationshipQuery.current));

  let clinical = $state<ClinicalState | undefined>(undefined);

  // Every field is optional, so saving the step is itself what completes it.
  async function saved() {
    await confirmAboutSetupItem();
    await getSetupHub().refresh();
    await goto(resolve("setup"));
  }
</script>

<div class="flex flex-col gap-6">
  <div
    class="flex flex-col gap-2 text-sm leading-relaxed text-muted-foreground"
    data-testid="about-intro"
  >
    {#if voice.kind === "self"}
      <p>
        Printed reports show your name and date of birth from here, and sleep reports use your age
        and sex to show what is typical. Everything here is optional.
      </p>
      <p>Your timezone is already filled in from earlier.</p>
    {:else if voice.kind === "named"}
      <p>
        Printed reports show {voice.name}'s name and date of birth from here, and sleep reports use
        their age and sex to show what is typical. Everything here is optional.
      </p>
      <p>The name and timezone you gave earlier are already filled in.</p>
    {:else}
      <p>
        Printed reports show the name and date of birth from here, and sleep reports use age and sex
        to show what is typical. Everything here is optional.
      </p>
      <p>The timezone you chose earlier is already filled in.</p>
    {/if}
  </div>

  <PatientClinicalForm onstate={(state) => (clinical = state)} onsaved={saved} />

  <FormActions
    formId="clinical-form"
    form={clinical?.form}
    pending={!!clinical?.weight.saving}
    error={clinical?.guard.submitError}
    focusError
    disabled={!clinical?.record}
  />
</div>
