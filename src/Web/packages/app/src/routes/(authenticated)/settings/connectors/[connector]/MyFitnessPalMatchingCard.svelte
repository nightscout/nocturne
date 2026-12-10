<script lang="ts">
  import { toast } from "svelte-sonner";
  import {
    getMyFitnessPalSettings,
    saveMyFitnessPalSettings,
  } from "#lib/api/generated/myFitnessPalSettings.generated.remote.js";
  import { MyFitnessPalMatchingSettingsSchema } from "@nocturne/api-client/schemas";
  import {
    Card,
    CardContent,
    CardDescription,
    CardHeader,
    CardTitle,
  } from "#lib/components/ui/card/index.js";
  import * as Alert from "#lib/components/ui/alert/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import { Switch } from "#lib/components/ui/switch/index.js";
  import ReadOnlyNotice from "#lib/components/settings/ReadOnlyNotice.svelte";
  import AlertTriangle from "@lucide/svelte/icons/triangle-alert";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import Utensils from "@lucide/svelte/icons/utensils";
  import {
    describeSubmitError,
    errorMessage,
  } from "#lib/forms/submit-error.js";

  let { canEdit }: { canEdit: boolean } = $props();

  const READ_FALLBACK = "We could not read the match settings. Try again.";
  const SAVE_FALLBACK = "We could not save the match settings. Try again.";

  const windowRule =
    MyFitnessPalMatchingSettingsSchema.shape.matchTimeWindowMinutes.unwrap();
  const minMinutes = windowRule.minValue ?? undefined;
  const maxMinutes = windowRule.maxValue ?? undefined;

  const query = getMyFitnessPalSettings();
  const settings = $derived(query.current);
  const readError = $derived(
    query.error ? (errorMessage(query.error) ?? READ_FALLBACK) : null
  );

  let editedEnabled = $state<boolean | undefined>(undefined);
  let editedMinutes = $state<number | undefined>(undefined);
  let isSaving = $state(false);
  let saveError = $state<string | null>(null);

  const enabled = $derived(
    editedEnabled ?? settings?.enableMatchNotifications ?? false
  );
  const minutes = $derived(editedMinutes ?? settings?.matchTimeWindowMinutes);

  const minutesValid = $derived(
    minutes !== undefined &&
      MyFitnessPalMatchingSettingsSchema.shape.matchTimeWindowMinutes.safeParse(
        minutes
      ).success
  );
  const dirty = $derived(
    editedEnabled !== undefined || editedMinutes !== undefined
  );
  const canSave = $derived(
    canEdit && settings !== undefined && dirty && minutesValid && !isSaving
  );

  function readMinutes(value: string) {
    editedMinutes = value.trim() === "" ? Number.NaN : Number(value);
  }

  async function save() {
    if (!settings || !canSave) return;
    isSaving = true;
    saveError = null;
    try {
      await saveMyFitnessPalSettings({
        ...settings,
        enableMatchNotifications: enabled,
        matchTimeWindowMinutes: minutes,
      });
      editedEnabled = undefined;
      editedMinutes = undefined;
      toast.success("Match settings saved");
    } catch (err) {
      saveError = describeSubmitError(err, SAVE_FALLBACK);
    } finally {
      isSaving = false;
    }
  }
</script>

<Card data-testid="myfitnesspal-matching">
  <CardHeader>
    <CardTitle class="flex items-center gap-2">
      <Utensils class="h-5 w-5" />
      Meal matching
    </CardTitle>
    <CardDescription>
      Choose if Nocturne tells you when a MyFitnessPal meal possibly matches a
      treatment
    </CardDescription>
  </CardHeader>
  <CardContent class="space-y-4">
    {#if !canEdit}
      <ReadOnlyNotice data-testid="myfitnesspal-matching-read-only">
        Only members who can manage this site's settings can change these
        settings.
      </ReadOnlyNotice>
    {/if}

    {#if readError}
      <Alert.Root
        variant="destructive"
        data-testid="myfitnesspal-matching-read-error"
      >
        <AlertTriangle class="h-4 w-4" />
        <Alert.Description>{readError}</Alert.Description>
      </Alert.Root>
      <Button variant="outline" onclick={() => query.refresh()}>
        Try again
      </Button>
    {:else if settings}
      <div class="flex items-center justify-between gap-4">
        <Label for="myfitnesspal-match-notifications">
          Tell me about a possible match
        </Label>
        <Switch
          id="myfitnesspal-match-notifications"
          checked={enabled}
          disabled={!canEdit || isSaving}
          onCheckedChange={(checked: boolean) => (editedEnabled = checked)}
        />
      </div>

      <div class="space-y-2">
        <Label for="myfitnesspal-match-window">Match window in minutes</Label>
        <Input
          id="myfitnesspal-match-window"
          type="number"
          step="1"
          min={minMinutes}
          max={maxMinutes}
          value={Number.isNaN(minutes) ? "" : minutes}
          disabled={!canEdit || isSaving}
          oninput={(event) => readMinutes(event.currentTarget.value)}
          aria-invalid={!minutesValid}
          class="w-full @md:w-40"
        />
        <p class="text-xs text-muted-foreground">
          A meal and a treatment can match when they are this many minutes apart
          or less.
          {#if minMinutes !== undefined && maxMinutes !== undefined}
            Enter a whole number from {minMinutes} to {maxMinutes}.
          {/if}
        </p>
      </div>

      {#if saveError}
        <Alert.Root
          variant="destructive"
          data-testid="myfitnesspal-matching-save-error"
        >
          <AlertTriangle class="h-4 w-4" />
          <Alert.Description>{saveError}</Alert.Description>
        </Alert.Root>
      {/if}

      {#if canEdit}
        <Button
          onclick={save}
          disabled={!canSave}
          data-testid="myfitnesspal-matching-save"
        >
          {#if isSaving}
            <Loader2 class="mr-2 h-4 w-4 animate-spin" />
          {/if}
          Save
        </Button>
      {/if}
    {/if}
  </CardContent>
</Card>
