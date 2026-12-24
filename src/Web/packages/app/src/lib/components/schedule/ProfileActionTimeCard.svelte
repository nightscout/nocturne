<script lang="ts">
  import Hourglass from "@lucide/svelte/icons/hourglass";
  import Pencil from "@lucide/svelte/icons/pencil";
  import {
    Card,
    CardContent,
    CardDescription,
    CardHeader,
    CardTitle,
  } from "#lib/components/ui/card/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import InsulinActionTimeNote from "#lib/components/patient/InsulinActionTimeNote.svelte";
  import { InsulinActionTimeSource, type InsulinActionTime } from "#lib/api/index.js";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import { hoursText } from "#lib/utils/count-phrases.svelte.js";
  import ProfileSaveNote from "./ProfileSaveNote.svelte";
  import { useProfileEdit } from "./profile-edit.svelte.js";

  interface Props {
    profileName: string;
    /** The profile's own insulin action time; 0 and nothing both mean that it has none */
    hours?: number;
    /** What the calculations use now, as the server resolves it */
    inUse?: InsulinActionTime;
    /** As on ProfileScheduleCard */
    versionId?: string;
    locked?: boolean;
    onediting?: (editing: boolean) => void;
  }

  let { profileName, hours, inUse, versionId, locked = false, onediting }: Props = $props();

  // As the server's InsulinActionTime.MaxEnteredHours
  const MAX_HOURS = 48;
  const saveErrorMessage = "We could not save the insulin action time.";

  const isSet = $derived((hours ?? 0) > 0);

  const editor = useProfileEdit({
    profileName: () => profileName,
    versionId: () => versionId,
    saveError: () => saveErrorMessage,
    onediting: (editing) => onediting?.(editing),
  });

  let typed = $state<number | null | undefined>(undefined);
  let saving = $state(false);
  let saveError = $state<string | null>(null);

  const validationError = $derived.by(() => {
    if (!((typed ?? 0) > 0)) return "The insulin action time must be greater than zero.";
    if ((typed ?? 0) > MAX_HOURS) return "The insulin action time must be 48 hours or less.";
    return null;
  });

  function edit() {
    typed = isSet ? hours : undefined;
    saveError = null;
    editor.start();
  }

  async function save() {
    if (validationError || typed == null) return;
    saving = true;
    saveError = null;
    try {
      await editor.save({ dia: typed });
    } catch (err) {
      saveError = describeSubmitError(err, saveErrorMessage);
    } finally {
      saving = false;
    }
  }
</script>

<Card data-testid="profile-action-time">
  <CardHeader class="pb-3">
    <div class="flex items-center justify-between gap-3">
      <div class="flex items-center gap-3">
        <div class="flex h-10 w-10 shrink-0 items-center justify-center rounded-lg bg-primary/10">
          <Hourglass class="h-5 w-5 text-primary" />
        </div>
        <div>
          <CardTitle class="text-base">Insulin action time (DIA)</CardTitle>
          <CardDescription size="sm">How long a dose of insulin lowers glucose</CardDescription>
        </div>
      </div>
      {#if versionId && isSet && !editor.open}
        <Button
          variant="ghost"
          size="sm"
          aria-label="Edit Insulin action time (DIA)"
          disabled={locked}
          onclick={edit}
        >
          <Pencil class="mr-1 h-4 w-4" />
          Edit
        </Button>
      {/if}
    </div>
  </CardHeader>
  <CardContent class="space-y-4">
    {#if editor.refusal}
      <p class="text-sm text-destructive" role="alert">{editor.refusal}</p>
    {/if}
    {#if editor.open}
      <div class="flex items-center gap-1.5">
        <Input
          type="number"
          step={0.5}
          min={0.5}
          max={MAX_HOURS}
          bind:value={typed}
          aria-label="Insulin action time (DIA)"
          class="w-24 text-right"
        />
        <span class="text-xs text-muted-foreground">hours</span>
      </div>
      {#if validationError}
        <p class="text-sm text-destructive">{validationError}</p>
      {/if}
    {:else if isSet}
      <p class="font-medium">{hoursText(hours ?? 0)}</p>
    {:else}
      <p class="font-medium">Not set</p>
      {#if versionId}
        <Button variant="outline" size="sm" disabled={locked} onclick={edit}>
          Set the insulin action time
        </Button>
      {/if}
    {/if}
    {#if inUse?.source === InsulinActionTimeSource.PrimaryInsulin}
      <InsulinActionTimeNote actionTime={inUse} voice={{ kind: "neutral" }} />
    {/if}
    {#if editor.open}
      <ProfileSaveNote>
        {#if isSet}
          The profile has the new value from now. Earlier dates keep the value they had.
        {:else}
          The profile has the value from now. Earlier dates stay without a value.
        {/if}
        A profile switch that an app sent can keep its own insulin action time until it ends.
      </ProfileSaveNote>
      {#if saveError}
        <p class="text-sm text-destructive" role="alert">{saveError}</p>
      {/if}
      <div class="flex justify-end gap-2">
        <Button variant="outline" disabled={saving} onclick={editor.close}>Cancel</Button>
        <Button disabled={saving || !!validationError} onclick={save}>
          {saving ? "Saving..." : "Save"}
        </Button>
      </div>
    {/if}
  </CardContent>
</Card>
