<script lang="ts">
  import Scale from "@lucide/svelte/icons/scale";
  import { labelFor } from "#lib/components/ui/enum-value.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import * as Select from "#lib/components/ui/select/index.js";
  import { FormField } from "#lib/forms/index.js";
  import { DiabetesType } from "#lib/api/index.js";
  import { diabetesTypeLabels, biologicalSexLabels } from "./labels.svelte";
  import { ClinicalState } from "./state.svelte";
  import UnsavedGuard from "#lib/components/shared/UnsavedGuard.svelte";
  import TimezoneCombobox from "./TimezoneCombobox.svelte";

  interface Props {
    onstate?: (state: ClinicalState) => void;
    /** Runs once the record, and the weight if it changed, have saved. */
    onsaved?: () => void | Promise<void>;
  }

  let { onstate, onsaved }: Props = $props();

  let formEl = $state<HTMLFormElement | null>(null);
  const clinical = new ClinicalState(() => formEl);

  $effect(() => {
    onstate?.(clinical);
  });
</script>

<form
  id="clinical-form"
  class="@container"
  bind:this={formEl}
  {...clinical.guard.enhance(async () => {
    const saved = await clinical.weight.save();
    if (saved) await onsaved?.();
    return saved;
  })}
>
  <!-- Hidden fields for read-only record data -->
  {#if clinical.record?.id}
    <input {...clinical.form.fields.id.as("hidden", clinical.record.id)} />
  {/if}
  {#if clinical.record?.avatarUrl}
    <input {...clinical.form.fields.avatarUrl.as("hidden", clinical.record.avatarUrl)} />
  {/if}
  {#if clinical.record?.createdAt}
    <input {...clinical.form.fields.createdAt.as("hidden", clinical.record.createdAt)} />
  {/if}
  {#if clinical.record?.modifiedAt}
    <input {...clinical.form.fields.modifiedAt.as("hidden", clinical.record.modifiedAt)} />
  {/if}

  <div class="grid gap-4 @sm:grid-cols-2">
    <FormField label="Diabetes type" id="diabetes-type" {...clinical.guard.field("diabetesType")}>
      {#snippet control(field)}
        <Select.Root
          type="single"
          name={clinical.form.fields.diabetesType.as("select").name}
          bind:value={clinical.diabetesType}
        >
          <Select.Trigger
            id={field.id}
            aria-invalid={field["aria-invalid"]}
            aria-describedby={field["aria-describedby"]}
          >
            {clinical.diabetesType
              ? (labelFor(diabetesTypeLabels(), clinical.diabetesType) ?? clinical.diabetesType)
              : "Select type"}
          </Select.Trigger>
          <Select.Content>
            <Select.Item value="" label="Not set" />
            {#each Object.entries(diabetesTypeLabels()) as [value, label] (value)}
              <Select.Item {value} {label} />
            {/each}
          </Select.Content>
        </Select.Root>
      {/snippet}
    </FormField>

    {#if clinical.diabetesType === DiabetesType.Other}
      <FormField label="Specify type" id="diabetes-type-other">
        {#snippet control(field)}
          <Input
            {...field}
            name={clinical.form.fields.diabetesTypeOther.as("text").name}
            bind:value={clinical.diabetesTypeOther}
            placeholder="For example, type 3c"
          />
        {/snippet}
      </FormField>
    {/if}

    <FormField label="Diagnosis date" id="diagnosis-date">
      {#snippet control(field)}
        <Input
          {...field}
          name={clinical.form.fields.diagnosisDate.as("date").name}
          type="date"
          autocomplete="off"
          bind:value={clinical.diagnosisDate}
        />
      {/snippet}
    </FormField>

    <FormField label="Date of birth" id="date-of-birth">
      {#snippet control(field)}
        <Input
          {...field}
          name={clinical.form.fields.dateOfBirth.as("date").name}
          type="date"
          autocomplete="bday"
          bind:value={clinical.dateOfBirth}
        />
      {/snippet}
    </FormField>

    <FormField
      label="Sex"
      id="sex"
      description="Biological sex, used with your age to show sex-specific typical ranges in sleep reports. Separate from pronouns."
    >
      {#snippet control(field)}
        <Select.Root
          type="single"
          name={clinical.form.fields.sex.as("select").name}
          bind:value={clinical.sex}
        >
          <Select.Trigger {...field}>
            {clinical.sex
              ? (labelFor(biologicalSexLabels(), clinical.sex) ?? clinical.sex)
              : "Select sex"}
          </Select.Trigger>
          <Select.Content>
            <Select.Item value="" label="Prefer not to say" />
            {#each Object.entries(biologicalSexLabels()) as [value, label] (value)}
              <Select.Item {value} {label} />
            {/each}
          </Select.Content>
        </Select.Root>
      {/snippet}
    </FormField>

    <FormField label="Preferred name" id="preferred-name">
      {#snippet control(field)}
        <Input
          {...field}
          name={clinical.form.fields.preferredName.as("text").name}
          autocomplete="nickname"
          bind:value={clinical.preferredName}
          placeholder="How you want to be addressed"
        />
      {/snippet}
    </FormField>

    <FormField label="Pronouns" id="pronouns">
      {#snippet control(field)}
        <Input
          {...field}
          name={clinical.form.fields.pronouns.as("text").name}
          bind:value={clinical.pronouns}
          placeholder="For example, she/her, he/him, they/them"
        />
      {/snippet}
    </FormField>

    <FormField
      label="Timezone"
      id="timezone"
      class="@sm:col-span-2"
      {...clinical.guard.field("timezone")}
    >
      {#snippet control(field)}
        <input {...clinical.form.fields.timezone.as("hidden", clinical.timezone)} />
        <TimezoneCombobox
          id={field.id}
          aria-invalid={field["aria-invalid"]}
          aria-describedby={field["aria-describedby"]}
          bind:value={clinical.timezone}
          placeholder="Search timezones..."
        />
      {/snippet}
      {#snippet hint()}
        {#if clinical.timezoneAutoDetected}
          <p class="text-xs text-muted-foreground">
            Detected automatically from your browser. Save to confirm. Alerts with time-of-day rules
            use this time zone to read window hours in your local time, starting from when you save.
          </p>
        {:else}
          <p class="text-xs text-muted-foreground">
            Used by alerts, schedules, and analytics. A change takes effect when you save. Past data
            is not reinterpreted.
          </p>
        {/if}
      {/snippet}
    </FormField>

    <FormField
      label="Weight (kg)"
      id="weight"
      description="Recorded to your weight history when you save, but only if it changed."
      issues={clinical.weight.saveError}
    >
      {#snippet control(field)}
        <div class="flex items-center gap-2">
          <Scale class="size-6 shrink-0 text-muted-foreground" />
          <Input
            {...field}
            type="number"
            step="0.1"
            min="0"
            bind:value={clinical.weight.weightKg}
            placeholder="For example, 70"
          />
        </div>
      {/snippet}
    </FormField>
  </div>
</form>

<UnsavedGuard dirty={clinical.guard.dirty && clinical.guard.touched} />
