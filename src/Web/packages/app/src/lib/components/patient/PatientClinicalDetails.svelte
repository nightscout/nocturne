<script lang="ts">
  import { getBodyWeights } from "#lib/api/generated/bodyWeights.generated.remote.js";
  import { getPatientRecord } from "#lib/api/generated/patientRecords.generated.remote.js";
  import { DiabetesType } from "#lib/api/index.js";
  import { remoteErrorMessage } from "#lib/api/remote-error.js";
  import { formatCalendarDate } from "#lib/components/calendar/calendar-date.js";
  import { LabeledValue, ReadFailed, ReadPending } from "#lib/components/shared/index.js";
  import { labelFor } from "#lib/components/ui/enum-value.js";
  import { formatLocale } from "#lib/utils/formatting.js";
  import { startQueries } from "#lib/utils/start-queries.js";
  import { biologicalSexLabels, diabetesTypeLabels } from "./labels.svelte";

  const recordQuery = getPatientRecord();
  const weightsQuery = getBodyWeights({ count: 1, skip: 0 });
  startQueries(recordQuery, weightsQuery);

  const record = $derived(recordQuery.current);
  const weights = $derived(weightsQuery.current);
  const error = $derived(recordQuery.error ?? weightsQuery.error);

  const diabetesType = $derived.by(() => {
    const type = record?.diabetesType;
    if (!type) return null;
    const label = labelFor(diabetesTypeLabels(), type) ?? type;
    return type === DiabetesType.Other && record?.diabetesTypeOther
      ? `${label} (${record.diabetesTypeOther})`
      : label;
  });

  function day(date: Date | string | null | undefined): string | null {
    if (!date) return null;
    const iso = typeof date === "string" ? date : date.toISOString();
    return formatCalendarDate(iso.slice(0, 10), formatLocale(), {
      year: "numeric",
      month: "short",
      day: "numeric",
    });
  }
</script>

{#if record && weights}
  {@const weightKg = weights[0]?.weightKg}
  <div class="@container">
    <dl class="grid gap-4 @sm:grid-cols-2">
      <LabeledValue label="Diabetes type" value={diabetesType} />
      <LabeledValue label="Diagnosis date" value={day(record.diagnosisDate)} />
      <LabeledValue label="Date of birth" value={day(record.dateOfBirth)} />
      <LabeledValue
        label="Sex"
        value={record.sex ? (labelFor(biologicalSexLabels(), record.sex) ?? record.sex) : null}
      />
      <LabeledValue label="Preferred name" value={record.preferredName} />
      <LabeledValue label="Pronouns" value={record.pronouns} />
      <LabeledValue label="Timezone" value={record.timezone} />
      <LabeledValue label="Weight" value={weightKg == null ? null : `${weightKg} kg`} />
    </dl>
  </div>
{:else if error}
  <ReadFailed
    compact
    message={remoteErrorMessage(error, "We could not load the patient record.")}
  />
{:else}
  <ReadPending />
{/if}
