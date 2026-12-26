<script lang="ts">
  import { page } from "$app/state";
  import { toast } from "svelte-sonner";
  import { satisfiesScope } from "#lib/authorization/scopes.js";
  import { labelFor } from "#lib/components/ui/enum-value.js";
  import { formatMediumDate } from "#lib/utils/formatting.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import * as Card from "#lib/components/ui/card/index.js";
  import { FormError, describeSubmitError, useSubmission } from "#lib/forms/index.js";
  import * as Dialog from "#lib/components/ui/dialog/index.js";
  import { ConfirmDialog } from "#lib/components/ui/confirm-dialog/index.js";
  import Syringe from "@lucide/svelte/icons/syringe";
  import Plus from "@lucide/svelte/icons/plus";
  import Pencil from "@lucide/svelte/icons/pencil";
  import Trash2 from "@lucide/svelte/icons/trash-2";
  import Save from "@lucide/svelte/icons/save";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import {
    type PatientInsulin,
    type InsulinFormulation,
    InsulinCategory,
    InsulinRole,
  } from "#lib/api/index.js";
  import { insulinCategoryLabels, insulinRoleLabels } from "./labels.svelte";
  import { InsulinListState } from "./state.svelte";
  import { EmptyState, ReadFailed, ReadPending } from "#lib/components/shared/index.js";
  import { syringeArtwork } from "#lib/watercolour-icons.js";
  import InsulinFormFields from "./InsulinFormFields.svelte";
  import { endsBeforeStart } from "./usage-dates";

  interface Props {
    /** "inline" = wizard-style card forms, "dialog" = settings-style dialog CRUD */
    variant?: "inline" | "dialog";
  }

  let { variant = "dialog" }: Props = $props();

  const canWrite = $derived(
    satisfiesScope(page.data.effectivePermissions ?? [], "therapy.readwrite")
  );

  const insulinList = new InsulinListState();
  const inlineSubmission = useSubmission();
  const dialogSubmission = useSubmission();

  // ── Helpers ──────────────────────────────────────────────────────

  function formatDate(date: Date | string | undefined): string {
    if (!date) return "";
    const d = new Date(date);
    return formatMediumDate(d);
  }

  /** Get formulations matching the selected category */
  function formulationsForCategory(category: string): InsulinFormulation[] {
    if (!category) return [];
    return insulinList.catalog.filter((f) => f.category === category);
  }

  /** Apply formulation defaults to form fields */
  function applyFormulation(formulation: InsulinFormulation) {
    return {
      name: formulation.name ?? "",
      dia: formulation.defaultDia ?? null,
      peak: formulation.defaultPeak ?? null,
      curve: formulation.curve ?? "",
      concentration: formulation.concentration ?? null,
    };
  }

  // ── Inline variant state ────────────────────────────────────────

  let showInlineForm = $state(false);
  let inlineCategory = $state<string>("");
  let inlineFormulationId = $state("");
  let inlineName = $state("");
  let inlineDia = $state<number | null>(null);
  let inlinePeak = $state<number | null>(null);
  let inlineCurve = $state("");
  let inlineConcentration = $state<number | null>(null);
  let inlineRole = $state<string | InsulinRole>(InsulinRole.Bolus);
  let inlineIsOwnInsulin = $state(false);

  let inlineFormulations = $derived(formulationsForCategory(inlineCategory));

  let canAddInline = $derived(inlineCategory !== "" && inlineName.trim() !== "");

  function onInlineCategoryChange() {
    // Reset formulation when category changes
    inlineFormulationId = "";
    inlineName = "";
    const isLongActing =
      inlineCategory === InsulinCategory.LongActing ||
      inlineCategory === InsulinCategory.UltraLongActing;
    inlineRole = isLongActing ? InsulinRole.Basal : InsulinRole.Bolus;
    inlineDia = null;
    inlinePeak = null;
    inlineCurve = "";
    inlineConcentration = null;
  }

  function onInlineFormulationChange() {
    const formulation = insulinList.catalog.find((f) => f.id === inlineFormulationId);
    if (formulation) {
      const defaults = applyFormulation(formulation);
      inlineName = defaults.name;
      inlineDia = defaults.dia;
      inlinePeak = defaults.peak;
      inlineCurve = defaults.curve;
      inlineConcentration = defaults.concentration;
    }
  }

  function resetInlineForm() {
    inlineCategory = "";
    inlineFormulationId = "";
    inlineName = "";
    inlineDia = null;
    inlinePeak = null;
    inlineCurve = "";
    inlineConcentration = null;
    inlineRole = InsulinRole.Bolus;
    inlineIsOwnInsulin = false;
    showInlineForm = false;
    inlineSubmission.clear();
  }

  // ── Dialog variant state ────────────────────────────────────────

  let dialogOpen = $state(false);
  let editing = $state<PatientInsulin | null>(null);
  let toDelete = $state.raw<PatientInsulin | null>(null);
  let isDeleting = $state(false);
  let deleteError = $state<string | null>(null);

  let insulinCategory = $state<string | InsulinCategory>(InsulinCategory.RapidActing);
  let insulinFormulationId = $state("");
  let insulinName = $state("");
  let insulinStartDate = $state("");
  let insulinEndDate = $state("");
  let insulinIsCurrent = $state(true);
  let insulinNotes = $state("");
  let insulinDia = $state<number | null>(null);
  let insulinPeak = $state<number | null>(null);
  let insulinCurve = $state("");
  let insulinConcentration = $state<number | null>(null);
  let insulinRole = $state<string | InsulinRole>(InsulinRole.Bolus);
  let insulinIsPrimary = $state(false);
  let insulinIsOwnInsulin = $state(false);

  let dialogFormulations = $derived(formulationsForCategory(insulinCategory));

  const activeForm = $derived(editing?.id ? insulinList.updateForm : insulinList.createForm);
  const dialogSaving = $derived(
    !!insulinList.createForm.pending || !!insulinList.updateForm.pending
  );
  // updateInsulin's schema is { id, request: PatientInsulinSchema } — fields must nest under
  // "request." for SvelteKit's dot-path form parsing; createInsulin's schema is flat.
  // updateInsulin takes the record's fields under `request`; createInsulin takes them flat.
  const insulinFields = $derived(
    editing?.id ? insulinList.updateForm.fields.request : insulinList.createForm.fields
  );

  function onDialogCategoryChange() {
    insulinFormulationId = "";
    insulinName = "";
    const isLongActing =
      insulinCategory === InsulinCategory.LongActing ||
      insulinCategory === InsulinCategory.UltraLongActing;
    insulinRole = isLongActing ? InsulinRole.Basal : InsulinRole.Bolus;
    insulinDia = null;
    insulinPeak = null;
    insulinCurve = "";
    insulinConcentration = null;
  }

  function onDialogFormulationChange() {
    const formulation = insulinList.catalog.find((f) => f.id === insulinFormulationId);
    if (formulation) {
      const defaults = applyFormulation(formulation);
      insulinName = defaults.name;
      insulinDia = defaults.dia;
      insulinPeak = defaults.peak;
      insulinCurve = defaults.curve;
      insulinConcentration = defaults.concentration;
    }
  }

  function openDialog(insulin?: PatientInsulin) {
    if (insulin) {
      editing = insulin;
      insulinCategory = insulin.insulinCategory ?? InsulinCategory.RapidActing;
      insulinFormulationId = insulin.formulationId ?? "";
      insulinName = insulin.name ?? "";
      insulinStartDate = insulin.startDate
        ? new Date(insulin.startDate).toISOString().split("T")[0]
        : "";
      insulinEndDate = insulin.endDate ? new Date(insulin.endDate).toISOString().split("T")[0] : "";
      insulinIsCurrent = insulin.isCurrent ?? true;
      insulinNotes = insulin.notes ?? "";
      // The API answers 0 for a time that is not set.
      insulinDia = insulin.dia || null;
      insulinPeak = insulin.peak || null;
      insulinCurve = insulin.curve ?? "";
      insulinConcentration = insulin.concentration ?? null;
      insulinRole = insulin.role ?? InsulinRole.Bolus;
      insulinIsPrimary = insulin.isPrimary ?? false;
      insulinIsOwnInsulin = insulin.isOwnInsulin ?? false;
    } else {
      editing = null;
      insulinCategory = InsulinCategory.RapidActing;
      insulinFormulationId = "";
      insulinName = "";
      insulinStartDate = "";
      insulinEndDate = "";
      insulinIsCurrent = true;
      insulinNotes = "";
      insulinDia = null;
      insulinPeak = null;
      insulinCurve = "";
      insulinConcentration = null;
      insulinRole = InsulinRole.Bolus;
      insulinIsPrimary = false;
      insulinIsOwnInsulin = false;
    }
    dialogSubmission.clear();
    dialogOpen = true;
  }

  function insulinLabel(insulin: PatientInsulin): string {
    return insulin.name || "Unknown insulin";
  }

  function askToDelete(insulin: PatientInsulin) {
    deleteError = null;
    toDelete = insulin;
  }

  // The reader can cancel while a delete runs, and ask to delete another insulin. A delete then
  // changes only the dialog it was started from.
  async function handleDelete() {
    const deleted = toDelete;
    if (!deleted?.id) return;
    isDeleting = true;
    deleteError = null;
    try {
      await insulinList.remove(deleted.id);
      if (toDelete === deleted) toDelete = null;
    } catch (err) {
      const reason = describeSubmitError(err, "Failed to delete the insulin.");
      if (toDelete === deleted) deleteError = reason;
      else toast.error(`Failed to delete ${insulinLabel(deleted)}`, { description: reason });
    } finally {
      isDeleting = false;
    }
  }
</script>

{#if variant === "inline"}
  <!-- ── Inline variant (wizard-style) ─────────────────────────── -->

  {#if insulinList.failed}
    <ReadFailed compact message="Could not load the insulins. Reload the page to try again." />
  {:else if insulinList.pending}
    <ReadPending />
  {:else if insulinList.items.length > 0}
    <div class="space-y-3">
      {#each insulinList.items as insulin (insulin.id)}
        <Card.Root>
          <Card.Header class="flex flex-row items-center gap-3 py-3">
            <div class="flex h-9 w-9 shrink-0 items-center justify-center rounded-md bg-muted">
              <Syringe class="h-4 w-4" />
            </div>
            <div class="flex-1 min-w-0">
              <Card.Title class="text-sm font-medium">
                {insulin.name || "Unknown insulin"}
              </Card.Title>
              <Card.Description size="sm">
                {insulin.insulinCategory
                  ? (insulinCategoryLabels()[insulin.insulinCategory] ?? insulin.insulinCategory)
                  : "Unknown category"}
                {#if insulin.role}
                  &middot; {insulinRoleLabels()[insulin.role] ?? insulin.role}
                {/if}
                {#if insulin.dia}
                  &middot; DIA {insulin.dia}h
                {/if}
                {#if insulin.isPrimary}
                  &middot; Primary
                {/if}
              </Card.Description>
            </div>
            {#if insulin.id}
              <Button
                variant="ghost-destructive"
                size="icon"
                class="shrink-0"
                aria-label="Delete {insulinLabel(insulin)}"
                onclick={() => askToDelete(insulin)}
              >
                <Trash2 class="h-4 w-4" />
              </Button>
            {/if}
          </Card.Header>
        </Card.Root>
      {/each}
    </div>
  {/if}

  {#if showInlineForm}
    <Card.Root>
      <Card.Header>
        <Card.Title class="text-sm">Add an insulin</Card.Title>
      </Card.Header>
      <form
        {...insulinList.createForm.enhance(async ({ submit }) => {
          await inlineSubmission.run(submit, () => {
            if (insulinList.createForm.result) resetInlineForm();
          });
        })}
      >
        <Card.Content class="space-y-4">
          <FormError issues={inlineSubmission.error} />
          <InsulinFormFields
            fields={insulinList.createForm.fields}
            bind:category={inlineCategory}
            bind:formulationId={inlineFormulationId}
            bind:name={inlineName}
            bind:role={inlineRole}
            bind:dia={inlineDia}
            bind:peak={inlinePeak}
            bind:concentration={inlineConcentration}
            bind:isOwnInsulin={inlineIsOwnInsulin}
            isNew
            formulations={inlineFormulations}
            catalog={insulinList.catalog}
            showExtendedFields={false}
            onCategoryChange={onInlineCategoryChange}
            onFormulationChange={onInlineFormulationChange}
          />

          <!-- Hidden fields for form submission -->
          <input {...insulinList.createForm.fields.isCurrent.as("hidden", true)} />
          {#if inlineDia != null}
            <input {...insulinList.createForm.fields.dia.as("hidden", inlineDia)} />
          {/if}
          {#if inlinePeak != null}
            <input {...insulinList.createForm.fields.peak.as("hidden", inlinePeak)} />
          {/if}
          {#if inlineCurve}
            <input {...insulinList.createForm.fields.curve.as("hidden", inlineCurve)} />
          {/if}
          {#if inlineConcentration != null}
            <input
              {...insulinList.createForm.fields.concentration.as("hidden", inlineConcentration)}
            />
          {/if}
          {#if inlineFormulationId}
            <input
              {...insulinList.createForm.fields.formulationId.as("hidden", inlineFormulationId)}
            />
          {/if}

          {#each insulinList.createForm.fields.allIssues() ?? [] as issue, i (i)}
            <p class="text-sm text-destructive">{issue.message}</p>
          {/each}
        </Card.Content>
        <Card.Footer class="flex justify-end gap-2">
          <Button
            type="button"
            variant="outline"
            onclick={resetInlineForm}
            disabled={!!insulinList.createForm.pending}
          >
            Cancel
          </Button>
          <Button type="submit" disabled={!canAddInline || !!insulinList.createForm.pending}>
            {insulinList.createForm.pending ? "Adding..." : "Add insulin"}
          </Button>
        </Card.Footer>
      </form>
    </Card.Root>
  {:else}
    <Button
      variant="outline"
      onclick={() => {
        inlineSubmission.clear();
        showInlineForm = true;
      }}
    >
      <Plus class="h-4 w-4 mr-1" />
      Add insulin
    </Button>
  {/if}
{:else}
  <!-- ── Dialog variant (settings-style) ───────────────────────── -->

  {#if insulinList.failed}
    <ReadFailed compact message="Could not load the insulins. Reload the page to try again." />
  {:else if insulinList.pending}
    <ReadPending />
  {:else if insulinList.items.length === 0}
    <EmptyState
      art={syringeArtwork}
      variant="outline"
      title="No insulins added yet"
      body={canWrite ? "Add your first insulin to get started." : undefined}
    />
  {:else}
    <div class="space-y-3">
      {#each insulinList.items as insulin (insulin.id)}
        <div class="flex flex-wrap items-center gap-x-2 gap-y-1 rounded-lg border p-3">
          <div class="min-w-0 grow basis-48 space-y-1">
            <div class="flex items-center gap-2 flex-wrap">
              <span class="font-medium text-sm">
                {insulin.name ?? "Unnamed"}
              </span>
              <Badge variant="secondary">
                {labelFor(insulinCategoryLabels(), insulin.insulinCategory) ??
                  insulin.insulinCategory}
              </Badge>
              {#if insulin.role}
                <Badge variant="outline">
                  {labelFor(insulinRoleLabels(), insulin.role) ?? insulin.role}
                </Badge>
              {/if}
              {#if insulin.isCurrent}
                <Badge variant="success">Current</Badge>
              {/if}
              {#if insulin.isPrimary}
                <Badge variant="default">Primary</Badge>
              {/if}
            </div>
            <div class="flex items-center gap-3 text-xs text-muted-foreground flex-wrap">
              {#if insulin.dia}
                <span>DIA {insulin.dia}h</span>
              {/if}
              {#if insulin.startDate}
                <span>From {formatDate(insulin.startDate)}</span>
              {/if}
              {#if insulin.endDate}
                <span>Until {formatDate(insulin.endDate)}</span>
              {/if}
            </div>
          </div>
          {#if canWrite}
            <div class="ml-auto flex items-center gap-1">
              <Button
                variant="ghost"
                size="icon"
                aria-label="Edit insulin"
                onclick={() => openDialog(insulin)}
              >
                <Pencil class="h-4 w-4" />
              </Button>
              <Button
                variant="ghost"
                size="icon"
                aria-label="Delete {insulinLabel(insulin)}"
                onclick={() => askToDelete(insulin)}
              >
                <Trash2 class="h-4 w-4 text-destructive" />
              </Button>
            </div>
          {/if}
        </div>
      {/each}
    </div>
  {/if}

  <!-- Add button for dialog variant -->
  {#if canWrite}
    <div class="pt-2">
      <Button size="sm" onclick={() => openDialog()}>
        <Plus class="mr-2 h-4 w-4" />
        Add insulin
      </Button>
    </div>
  {/if}

  <!-- Insulin Dialog -->
  <Dialog.Root bind:open={dialogOpen}>
    <Dialog.Content class="sm:max-w-lg max-h-[90vh] overflow-y-auto">
      <Dialog.Header>
        <Dialog.Title>
          {editing ? "Edit insulin" : "Add insulin"}
        </Dialog.Title>
        <Dialog.Description>
          {editing
            ? "Update the details of this insulin."
            : "Add an insulin to your patient record."}
        </Dialog.Description>
      </Dialog.Header>

      <form
        {...activeForm.enhance(async ({ submit }) => {
          await dialogSubmission.run(submit, () => {
            if (activeForm.result) dialogOpen = false;
          });
        })}
      >
        <FormError issues={dialogSubmission.error} />
        {#if editing?.id}
          <input {...insulinList.updateForm.fields.id.as("hidden", editing.id)} />
        {/if}
        <div class="space-y-4 py-4">
          <InsulinFormFields
            fields={insulinFields}
            bind:category={insulinCategory}
            bind:formulationId={insulinFormulationId}
            bind:name={insulinName}
            bind:role={insulinRole}
            bind:dia={insulinDia}
            bind:peak={insulinPeak}
            bind:concentration={insulinConcentration}
            bind:isOwnInsulin={insulinIsOwnInsulin}
            isNew={!editing}
            bind:startDate={insulinStartDate}
            bind:endDate={insulinEndDate}
            bind:isCurrent={insulinIsCurrent}
            bind:isPrimary={insulinIsPrimary}
            bind:notes={insulinNotes}
            formulations={dialogFormulations}
            catalog={insulinList.catalog}
            showExtendedFields={true}
            onCategoryChange={onDialogCategoryChange}
            onFormulationChange={onDialogFormulationChange}
          />

          <!-- Hidden fields for form submission -->
          {#if insulinDia != null}
            <input {...insulinFields.dia.as("hidden", insulinDia)} />
          {/if}
          {#if insulinPeak != null}
            <input {...insulinFields.peak.as("hidden", insulinPeak)} />
          {/if}
          {#if insulinCurve}
            <input {...insulinFields.curve.as("hidden", insulinCurve)} />
          {/if}
          {#if insulinConcentration != null}
            <input {...insulinFields.concentration.as("hidden", insulinConcentration)} />
          {/if}
          {#if insulinFormulationId}
            <input {...insulinFields.formulationId.as("hidden", insulinFormulationId)} />
          {/if}

          {#each activeForm.fields.allIssues() ?? [] as issue, i (i)}
            <p class="text-sm text-destructive">{issue.message}</p>
          {/each}
        </div>

        <Dialog.Footer>
          <Button type="button" variant="outline" onclick={() => (dialogOpen = false)}>
            Cancel
          </Button>
          <Button
            type="submit"
            disabled={dialogSaving || endsBeforeStart(insulinStartDate, insulinEndDate)}
          >
            {#if dialogSaving}
              <Loader2 class="mr-2 h-4 w-4 animate-spin" />
            {:else}
              <Save class="mr-2 h-4 w-4" />
            {/if}
            {editing ? "Update" : "Add"} Insulin
          </Button>
        </Dialog.Footer>
      </form>
    </Dialog.Content>
  </Dialog.Root>
{/if}

<ConfirmDialog
  open={toDelete !== null}
  onOpenChange={(open) => {
    if (!open) toDelete = null;
  }}
  title="Delete insulin"
  confirmLabel="Delete"
  destructive
  busy={isDeleting}
  onConfirm={handleDelete}
>
  {#snippet description()}
    Nocturne deletes <strong>{toDelete ? insulinLabel(toDelete) : ""}</strong> from your insulin
    list. You cannot undo this action.
  {/snippet}

  {#if deleteError}
    <p role="alert" class="text-sm text-destructive">{deleteError}</p>
  {/if}
</ConfirmDialog>
