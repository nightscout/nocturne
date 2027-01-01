<script lang="ts">
  import * as Alert from "#lib/components/ui/alert/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { ConfirmDialog } from "#lib/components/ui/confirm-dialog/index.js";
  import {
    confirmGlookoMode,
    describeGlookoMode,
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
    type SyncDataType,
  } from "@nocturne/api-client";
  import AlertTriangle from "@lucide/svelte/icons/triangle-alert";
  import Clock from "@lucide/svelte/icons/clock";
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

  /** The change that the dialog asks about. It stays while the dialog closes. */
  let question = $state<GlookoModeStatus | null>(null);
  /** Whether the dialog asks again, because the settings changed after the last answer. */
  let askedAgain = $state(false);
  /** What waits for the answer. */
  let waiting = $state<((yes: boolean) => void) | null>(null);
  let confirming = $state(false);
  let failure = $state<string | null>(null);

  function modeName(mode: GlookoReadMode | undefined): string {
    if (mode === GlookoReadMode.Ssv2) return "Granular Sync";
    return mode === GlookoReadMode.V2 ? "V2 API" : "V3 API";
  }

  const typeNames = (types: SyncDataType[] | undefined) =>
    formatList((types ?? []).map(dataTypeLabel));
  const otherMode = (of: GlookoModeStatus) => of.asked !== of.inUse;

  function ask(about: GlookoModeStatus, again = false): Promise<boolean> {
    question = about;
    askedAgain = again;
    return new Promise((resolve) => {
      waiting = resolve;
    });
  }

  function answer(yes: boolean) {
    const answered = waiting;
    waiting = null;
    answered?.(yes);
  }

  /**
   * Asks before settings with another mode are saved. Resolves to false when the person cancels, to
   * the change they agreed to, or to null when these settings need no question here.
   */
  export async function askBeforeSave(
    settings: Record<string, unknown>,
    syncs: boolean
  ): Promise<GlookoModeStatus | false | null> {
    failure = null;
    if (!canManage || !syncs) return null;

    // A query travels in the address, so nothing but the switches goes along.
    const wanted = await describeGlookoMode(
      Object.fromEntries(
        Object.entries(settings).filter(
          (entry): entry is [string, boolean] => typeof entry[1] === "boolean"
        )
      )
    );
    if (wanted.asked === status?.asked || !wanted.needsConfirmation || !otherMode(wanted)) {
      return null;
    }
    return (await ask(wanted)) ? wanted : false;
  }

  /** Reads the state again, after a write that changes it. */
  export function refresh() {
    void statusQuery.refresh().catch(() => {});
  }

  /**
   * Makes the change that the person agreed to, after its settings are saved. Asks again when the
   * settings now ask for another change. Resolves to whether it was made.
   */
  export async function confirm(agreed: GlookoModeStatus): Promise<boolean> {
    confirming = true;
    failure = null;
    try {
      for (let change = agreed; change.asked;) {
        const { outcome } = await confirmGlookoMode({
          mode: change.asked,
          types: change.deletesTypes ?? [],
        });
        if (outcome === GlookoModeChangeOutcome.Changed) {
          // The page does not wait for the import. When it stops, a scheduled sync does it again.
          void triggerConnectorSync({ id: connectorId, request: {} }).then(refresh, refresh);
          return true;
        }

        const now = outcome === GlookoModeChangeOutcome.NotWaiting ? await current() : change;
        if (!now?.deletesTypes?.length || sameChange(now, change)) {
          failure = outcomeText(outcome);
          return false;
        }
        if (!(await ask(now, true))) {
          failure =
            "The settings are saved, and Nocturne deleted nothing. The change waits until a person confirms it.";
          return false;
        }
        change = now;
      }
    } catch (e) {
      failure = describeSubmitError(e, "Nocturne could not change the sync mode. Try again.");
    } finally {
      confirming = false;
    }
    return false;
  }

  async function current(): Promise<GlookoModeStatus | undefined> {
    await statusQuery.refresh();
    return statusQuery.current;
  }

  function sameChange(one: GlookoModeStatus, other: GlookoModeStatus): boolean {
    return one.asked === other.asked && one.deletesTypes?.join() === other.deletesTypes?.join();
  }

  async function review() {
    if (!status?.asked) return;
    failure = null;
    const reviewed = status;
    if (await ask(reviewed)) await confirm(reviewed);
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
        return "The settings changed while this question was open, so Nocturne deleted nothing. Reload the page.";
      default:
        return "The delete stopped before it was complete. Confirm the change again.";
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
{/if}

{#if status?.deleteStopped}
  <Alert.Root variant="destructive" data-testid="glooko-mode-stopped">
    <AlertTriangle class="h-4 w-4" />
    <Alert.Title>Some Glooko records are possibly missing</Alert.Title>
    <Alert.Description>
      <p>
        WARNING: A change of the sync mode stopped before it was complete. Insulin on board and
        carbs on board can be too low. Do not use them for treatment decisions until the change is
        complete.
      </p>
      {#if status.needsConfirmation}
        {@render reviewAction("Review the change")}
      {:else}
        <p>
          The change was about types of data that are off now. To complete it, turn them on again,
          and then confirm the change.
        </p>
      {/if}
    </Alert.Description>
  </Alert.Root>
{:else if status?.importing}
  <Alert.Root data-testid="glooko-mode-importing">
    <Clock class="h-4 w-4" />
    <Alert.Title>Nocturne imports the Glooko records again</Alert.Title>
    <Alert.Description>
      <p>
        WARNING: Until the import is complete, insulin on board and carbs on board can be too low.
        Do not use them for treatment decisions during that time.
      </p>
      <p>
        The import is complete after the first full sync. If a sync fails, the next scheduled sync
        tries again.
      </p>
    </Alert.Description>
  </Alert.Root>
{/if}

{#if status?.needsConfirmation && !status.deleteStopped && otherMode(status)}
  <Alert.Root data-testid="glooko-mode-waiting">
    <Info class="h-4 w-4" />
    <Alert.Title>A change of the sync mode waits for you</Alert.Title>
    <Alert.Description>
      <p>
        Selected sync mode: {modeName(status.asked)}. Sync mode in use: {modeName(status.inUse)}.
        Nocturne starts to use the selected mode when a person confirms the change.
      </p>
      {@render reviewAction("Review the change")}
    </Alert.Description>
  </Alert.Root>
{:else if status && !status.deleteStopped && (status.turnedOn?.length ?? 0) > 0}
  <Alert.Root data-testid="glooko-mode-types">
    <Info class="h-4 w-4" />
    <Alert.Title>Some older records are from another sync mode</Alert.Title>
    <Alert.Description>
      <p>
        These types were off when the sync mode changed: {typeNames(status.turnedOn)}. Nocturne adds
        only their newer records until a person confirms the import of the older ones.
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
      {#if (status.notImportedTwice?.length ?? 0) > 0}
        <p>
          {#if status.needsConfirmation && !status.onlyTurnedOn}
            After the change above, records of these types stay stored twice, because the settings
            of this connector do not import them: {typeNames(status.notImportedTwice)}.
          {:else if (status.repairedTwice?.length ?? 0) > 0}
            The import above repairs only these types: {typeNames(status.repairedTwice)}. The other
            records stay as they are, because Nocturne cannot repair them while this connector does
            not import these types: {typeNames(status.notImportedTwice)}.
          {:else}
            All these records stay as they are, because Nocturne cannot repair them while this
            connector does not import these types: {typeNames(status.notImportedTwice)}.
          {/if}
        </p>
      {/if}
      {#if status.twiceBeforeImport}
        <p>
          Some of those days are too old to import again. To repair them, select "Delete data" on
          this page, and then select "Allow re-import". After that, select the start of your history
          in "Fill in missing history".
        </p>
      {/if}
      {#if status.repairsStoredTwice}
        {#if status.needsConfirmation}
          <p>The change above repairs them.</p>
        {:else}
          {@render reviewAction("Review the repair")}
        {/if}
      {/if}
    </Alert.Description>
  </Alert.Root>
{/if}

<ConfirmDialog
  open={waiting !== null}
  onOpenChange={(open) => {
    if (!open) answer(false);
  }}
  confirmLabel="Delete and import again"
  destructive
  onConfirm={() => answer(true)}
>
  {#snippet title()}
    {#if question && otherMode(question)}
      Change the sync mode to {modeName(question.asked)}?
    {:else}
      Import the Glooko records again?
    {/if}
  {/snippet}
  {#snippet description()}
    {#if question?.deletesFrom}
      Nocturne deletes the Glooko records from {formatMediumDate(question.deletesFrom)} until now.
      Then it imports them from Glooko again. Older records stay.
    {:else}
      Nocturne deletes the Glooko records of all dates. Then it imports them from Glooko again.
    {/if}
  {/snippet}
  {#if question}
    <div class="space-y-3 text-sm" data-testid="glooko-mode-question">
      {#if askedAgain}
        <p>The settings changed after the last question, so Nocturne deleted nothing yet.</p>
      {/if}
      {#if question.deletesTypes?.length}
        <p>
          {#if question.onlyTurnedOn}
            This change is only for these types: {typeNames(question.deletesTypes)}.
          {:else}
            Nocturne deletes these types, and imports them again:
            {typeNames(question.deletesTypes)}.
          {/if}
        </p>
      {/if}
      {#if !question.onlyTurnedOn}
        <p>Records that this sync mode does not import stay.</p>
      {/if}
      <p class="font-medium">
        WARNING: Until the import is complete, insulin on board and carbs on board are too low. Do
        not use them for treatment decisions during that time.
      </p>
      <p>
        If a person changed one of these records, it goes back to the values in Glooko. If a person
        deleted one, it comes back.
      </p>
      {#if question.mealsWithFood}
        <p data-testid="glooko-mode-food">
          {plural(question.mealsWithFood, [
            "# meal that Nocturne deletes has food that this import does not include.",
            "# meals that Nocturne deletes have food that this import does not include.",
          ])}
          The food stays with a meal if Glooko sends that meal again with the same time and the same
          carbs. If not, the meal loses its food.
        </p>
      {/if}
      {#if question.editedRecords || question.deletedRecords}
        <ul class="list-disc pl-5" data-testid="glooko-mode-counts">
          {#if question.editedRecords}
            <li>
              {plural(question.editedRecords, [
                "At least # changed record",
                "At least # changed records",
              ])}
            </li>
          {/if}
          {#if question.deletedRecords}
            <li>
              {plural(question.deletedRecords, [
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
