<script lang="ts">
  import * as Alert from "#lib/components/ui/alert/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { ConfirmDialog } from "#lib/components/ui/confirm-dialog/index.js";
  import {
    confirmGlookoMode,
    getGlookoMode,
  } from "#lib/api/generated/glookoModes.generated.remote.js";
  import { triggerConnectorSync } from "#lib/api/generated/services.generated.remote.js";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import { dataTypeLabel } from "#lib/utils/data-type-labels.svelte.js";
  import { formatList, formatMediumDate } from "#lib/utils/formatting.js";
  import { plural } from "#lib/utils/plural.js";
  import {
    GlookoModeChangeOutcome,
    GlookoReadMode,
    type GlookoModeStatus,
  } from "@nocturne/api-client";
  import AlertTriangle from "@lucide/svelte/icons/triangle-alert";
  import CircleCheck from "@lucide/svelte/icons/circle-check-big";
  import Info from "@lucide/svelte/icons/info";

  interface Props {
    connectorId: string;
    /** Whether the connector syncs. Without a sync, nothing would import the records again. */
    isActive: boolean;
    /** Whether the reader can confirm a change, which deletes records. */
    canManage: boolean;
  }

  const { connectorId, isActive, canManage }: Props = $props();

  const statusQuery = getGlookoMode(undefined);
  const status = $derived(statusQuery.current);

  /** The change that the dialog asks about, and what waits for the answer. */
  let question = $state<{ status: GlookoModeStatus; answer: (yes: boolean) => void } | null>(null);
  let confirming = $state(false);
  let importing = $state(false);
  let failure = $state<string | null>(null);

  function modeName(mode: GlookoReadMode | undefined): string {
    if (mode === GlookoReadMode.Ssv2) return "Granular Sync";
    return mode === GlookoReadMode.V2 ? "the V2 API" : "the V3 API";
  }

  const typeNames = (of: GlookoModeStatus) => formatList((of.turnedOn ?? []).map(dataTypeLabel));
  const otherMode = (of: GlookoModeStatus) => of.asked !== of.inUse;
  /** Whether the change is about the types that were turned on alone. */
  const typesOnly = (of: GlookoModeStatus) =>
    !otherMode(of) && !of.storedTwice && (of.turnedOn?.length ?? 0) > 0;

  function ask(about: GlookoModeStatus): Promise<boolean> {
    return new Promise((resolve) => {
      question = { status: about, answer: resolve };
    });
  }

  function answer(yes: boolean) {
    const asked = question;
    question = null;
    asked?.answer(yes);
  }

  /**
   * Asks before settings with another mode are saved. Resolves to false when the person cancels, to
   * the mode they agreed to, or to null when these settings need no question here.
   */
  export async function askBeforeSave(
    settings: Record<string, unknown>,
    syncs: boolean
  ): Promise<GlookoReadMode | false | null> {
    failure = null;
    importing = false;
    if (!canManage || !syncs) return null;

    const flag = (value: unknown) => (typeof value === "boolean" ? value : undefined);
    const wanted = await getGlookoMode({
      useV3Api: flag(settings.useV3Api),
      useSsv2Sync: flag(settings.useSsv2Sync),
    });
    if (wanted.asked === status?.asked || !wanted.needsConfirmation || !otherMode(wanted)) {
      return null;
    }
    return (await ask(wanted)) ? (wanted.asked ?? null) : false;
  }

  /** Reads the state again, after a write that changes it. */
  export function refresh() {
    void statusQuery.refresh().catch(() => {});
  }

  /** Makes the change that the person agreed to, after its settings are saved. */
  export async function confirm(mode: GlookoReadMode): Promise<void> {
    confirming = true;
    failure = null;
    importing = false;
    try {
      const { outcome } = await confirmGlookoMode({ mode });
      if (outcome === GlookoModeChangeOutcome.Changed) {
        importing = true;
        // The page does not wait for the import. When it stops, a scheduled sync does it again.
        void triggerConnectorSync({ id: connectorId, request: {} }).catch(() => {});
      } else {
        failure = outcomeText(outcome);
      }
    } catch (e) {
      failure = describeSubmitError(e, "Nocturne could not change the sync mode. Try again.");
    } finally {
      confirming = false;
    }
  }

  async function review() {
    if (!status?.asked) return;
    failure = null;
    const mode = status.asked;
    if (await ask(status)) await confirm(mode);
  }

  function outcomeText(outcome: GlookoModeChangeOutcome | undefined): string {
    switch (outcome) {
      case GlookoModeChangeOutcome.ConnectorOff:
        return "The connector is off, so Nocturne deleted nothing. Enable the connector, then confirm the change.";
      case GlookoModeChangeOutcome.SignInFailed:
        return "The sign-in to Glooko failed, so Nocturne deleted nothing. Make sure that the email and password are correct, then confirm the change.";
      case GlookoModeChangeOutcome.SyncRunning:
        return "A sync or a delete is in progress, so Nocturne deleted nothing. Wait until it is complete, then confirm the change.";
      case GlookoModeChangeOutcome.NotWaiting:
        return "The settings changed while this question was open, so Nocturne deleted nothing. Read the settings again.";
      default:
        return "WARNING: The delete stopped before it was complete. Some records are missing, and insulin on board and carbs on board can be too low. Confirm the change again.";
    }
  }
</script>

{#snippet reviewAction(label: string)}
  {#if !canManage}
    <p>Only members who can manage this site's settings can confirm this change.</p>
  {:else if !isActive}
    <p>The connector is off. To confirm this change, enable the connector first.</p>
  {:else}
    <Button
      size="sm"
      variant="outline"
      class="mt-2"
      disabled={confirming}
      onclick={() => void review()}
      data-testid="glooko-mode-review"
    >
      {label}
    </Button>
  {/if}
{/snippet}

{#if failure}
  <Alert.Root variant="destructive" data-testid="glooko-mode-failure">
    <AlertTriangle class="h-4 w-4" />
    <Alert.Title>The sync mode did not change</Alert.Title>
    <Alert.Description><p>{failure}</p></Alert.Description>
  </Alert.Root>
{:else if importing}
  <Alert.Root data-testid="glooko-mode-importing">
    <CircleCheck class="h-4 w-4" />
    <Alert.Title>Nocturne imports the Glooko records again</Alert.Title>
    <Alert.Description>
      <p>
        The import is complete after the first full sync. If a sync fails, the next scheduled sync
        tries again.
      </p>
      <p>
        WARNING: Until the import is complete, insulin on board and carbs on board can be too low.
      </p>
    </Alert.Description>
  </Alert.Root>
{/if}

{#if status?.needsConfirmation && otherMode(status)}
  <Alert.Root data-testid="glooko-mode-waiting">
    <Info class="h-4 w-4" />
    <Alert.Title>A change of the sync mode waits for you</Alert.Title>
    <Alert.Description>
      <p>
        The settings select {modeName(status.asked)}. Nocturne still syncs with
        {modeName(status.inUse)} until a person confirms the change.
      </p>
      {@render reviewAction("Review the change")}
    </Alert.Description>
  </Alert.Root>
{:else if status && (status.turnedOn?.length ?? 0) > 0}
  <Alert.Root data-testid="glooko-mode-types">
    <Info class="h-4 w-4" />
    <Alert.Title>Some older records are from another sync mode</Alert.Title>
    <Alert.Description>
      <p>
        These types were off when the sync mode changed: {typeNames(status)}. Nocturne adds only
        their newer records until a person confirms the import of the older ones.
      </p>
      {@render reviewAction("Review the import")}
    </Alert.Description>
  </Alert.Root>
{/if}

{#if status?.storedTwice}
  <Alert.Root data-testid="glooko-mode-twice">
    <AlertTriangle class="h-4 w-4" />
    <Alert.Title>Some records are possibly stored twice</Alert.Title>
    <Alert.Description>
      <p>
        Two sync modes stored Glooko records for the same days. Insulin and carbs of those days can
        count twice.
      </p>
      {#if !status.repairsStoredTwice}
        <p>
          Some of those days are older than {modeName(status.asked)} can import again. To repair
          them, select "Delete data" on this page, and then select "Allow re-import".
        </p>
      {:else if !status.needsConfirmation}
        {@render reviewAction("Review the repair")}
      {:else}
        <p>The change above repairs them.</p>
      {/if}
    </Alert.Description>
  </Alert.Root>
{/if}

<ConfirmDialog
  open={question !== null}
  onOpenChange={(open) => {
    if (!open) answer(false);
  }}
  confirmLabel="Delete and import again"
  destructive
  onConfirm={() => answer(true)}
>
  {#snippet title()}
    {#if question && otherMode(question.status)}
      Change the sync mode to {modeName(question.status.asked)}?
    {:else}
      Import the Glooko records again?
    {/if}
  {/snippet}
  {#snippet description()}
    {#if question?.status.deletesFrom}
      Nocturne deletes the Glooko records from {formatMediumDate(question.status.deletesFrom)} until
      now. Then it imports them from Glooko again. Older records stay.
    {:else}
      Nocturne deletes the Glooko records of all dates. Then it imports them from Glooko again.
    {/if}
  {/snippet}
  {#if question}
    <div class="space-y-3 text-sm" data-testid="glooko-mode-question">
      {#if typesOnly(question.status)}
        <p>This change is only for these types: {typeNames(question.status)}.</p>
      {:else}
        <p>Records that {modeName(question.status.asked)} does not import stay.</p>
      {/if}
      <p class="font-medium">
        WARNING: Until the import is complete, insulin on board and carbs on board are too low. Do
        not use them for treatment decisions during that time.
      </p>
      <p>
        If a person changed one of these records, it goes back to the values in Glooko. If a person
        deleted one, it comes back.
      </p>
      {#if question.status.editedRecords || question.status.deletedRecords}
        <ul class="list-disc pl-5" data-testid="glooko-mode-counts">
          {#if question.status.editedRecords}
            <li>
              {plural(question.status.editedRecords, [
                "At least # changed record",
                "At least # changed records",
              ])}
            </li>
          {/if}
          {#if question.status.deletedRecords}
            <li>
              {plural(question.status.deletedRecords, [
                "At least # deleted record",
                "At least # deleted records",
              ])}
            </li>
          {/if}
        </ul>
      {/if}
    </div>
  {/if}
</ConfirmDialog>
