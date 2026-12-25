<script lang="ts">
  import { page } from "$app/state";
  import Clock from "@lucide/svelte/icons/clock";
  import * as Card from "#lib/components/ui/card/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import { FormError } from "#lib/forms/index.js";
  import { satisfiesScope } from "#lib/authorization/scopes.js";
  import { remoteErrorMessage } from "#lib/api/remote-error.js";
  import { LabeledValue, ReadOnlyNote } from "#lib/components/shared/index.js";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import {
    getCarbAbsorptionRate,
    setCarbAbsorptionRate,
  } from "#lib/api/generated/patientRecords.generated.remote.js";

  interface Props {
    /** Says in the card that the reader cannot change it, where the page does not say so. */
    explainReadOnly?: boolean;
  }

  let { explainReadOnly = false }: Props = $props();

  const canWrite = $derived(
    satisfiesScope(page.data.effectivePermissions ?? [], "therapy.readwrite")
  );

  const stored = getCarbAbsorptionRate();

  /** What the owner typed; undefined until they type, so the stored value shows. */
  let typed = $state<number | null | undefined>(undefined);
  let saving = $state(false);
  let error = $state<string | undefined>(undefined);

  const value = $derived(typed === undefined ? (stored.current?.gramsPerHour ?? null) : typed);

  async function save() {
    saving = true;
    error = undefined;
    try {
      await setCarbAbsorptionRate({ gramsPerHour: value });
      typed = undefined;
    } catch (err) {
      error = describeSubmitError(err, "We could not save the carbs absorbed per hour.");
    } finally {
      saving = false;
    }
  }
</script>

<Card.Root id="carb-absorption-rate">
  <Card.Header>
    <div class="flex items-center gap-2">
      <Clock class="h-5 w-5 text-muted-foreground" />
      <Card.Title>Carbs absorbed per hour</Card.Title>
    </div>
    <Card.Description>
      Carbs on board uses this when the therapy profile does not set it.
    </Card.Description>
  </Card.Header>
  {#if canWrite}
    <Card.Content class="flex flex-wrap items-end gap-3">
      <div class="flex flex-col gap-2">
        <Label for="carb-absorption-rate-input">Carbs absorbed per hour</Label>
        <div class="flex items-center gap-1.5">
          <Input
            id="carb-absorption-rate-input"
            type="number"
            step={1}
            min={1}
            class="w-24 text-right"
            value={value ?? ""}
            onchange={(e: Event & { currentTarget: HTMLInputElement }) => {
              const entered = e.currentTarget.valueAsNumber;
              typed = Number.isNaN(entered) ? null : entered;
            }}
          />
          <span class="text-xs text-muted-foreground">g/hr</span>
        </div>
      </div>
      <Button disabled={saving || typed === undefined} onclick={save}>
        {saving ? "Saving..." : "Save"}
      </Button>
      <FormError issues={error} />
    </Card.Content>
  {:else}
    <Card.Content class="space-y-4">
      {#if explainReadOnly}
        <ReadOnlyNote of="card" />
      {/if}
      {#if stored.current}
        {@const rate = stored.current.gramsPerHour}
        <dl>
          <LabeledValue
            label="Carbs absorbed per hour"
            value={rate == null ? null : `${rate} g/hr`}
          />
        </dl>
      {:else if stored.error}
        <FormError
          issues={remoteErrorMessage(
            stored.error,
            "We could not load the carbs absorbed per hour."
          )}
        />
      {/if}
    </Card.Content>
  {/if}
</Card.Root>
