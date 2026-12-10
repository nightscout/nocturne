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
  import AlertTriangle from "@lucide/svelte/icons/triangle-alert";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import Utensils from "@lucide/svelte/icons/utensils";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import { remoteErrorMessage } from "#lib/api/remote-error.js";

  const READ_FALLBACK = "We could not read the match settings. Try again.";
  const SAVE_FALLBACK = "We could not save the match settings. Try again.";

  type Field =
    | "matchTimeWindowMinutes"
    | "matchCarbTolerancePercent"
    | "matchCarbToleranceGrams";

  const bounds = (field: Field) => {
    const rule = MyFitnessPalMatchingSettingsSchema.shape[field].unwrap();
    return {
      min: rule.minValue ?? undefined,
      max: rule.maxValue ?? undefined,
    };
  };
  const windowBounds = bounds("matchTimeWindowMinutes");
  const percentBounds = bounds("matchCarbTolerancePercent");
  const gramsBounds = bounds("matchCarbToleranceGrams");

  const query = getMyFitnessPalSettings();
  const settings = $derived(query.current);
  const readError = $derived(
    query.error ? remoteErrorMessage(query.error, READ_FALLBACK) : null
  );

  let editedEnabled = $state<boolean | undefined>(undefined);
  let edited = $state<Partial<Record<Field, number>>>({});
  let isSaving = $state(false);
  let saveError = $state<string | null>(null);

  const enabled = $derived(
    editedEnabled ?? settings?.enableMatchNotifications ?? false
  );
  const value = (field: Field) => edited[field] ?? settings?.[field];
  const isValid = (field: Field) =>
    MyFitnessPalMatchingSettingsSchema.shape[field].safeParse(value(field))
      .success && value(field) !== undefined;

  const fieldsValid = $derived(
    isValid("matchTimeWindowMinutes") &&
      isValid("matchCarbTolerancePercent") &&
      isValid("matchCarbToleranceGrams")
  );
  const dirty = $derived(
    editedEnabled !== undefined || Object.keys(edited).length > 0
  );
  const canSave = $derived(
    settings !== undefined && dirty && fieldsValid && !isSaving
  );

  function read(field: Field, text: string) {
    edited[field] = text.trim() === "" ? Number.NaN : Number(text);
  }

  async function save() {
    if (!settings || !canSave) return;
    isSaving = true;
    saveError = null;
    try {
      await saveMyFitnessPalSettings({
        ...settings,
        enableMatchNotifications: enabled,
        matchTimeWindowMinutes: value("matchTimeWindowMinutes"),
        matchCarbTolerancePercent: value("matchCarbTolerancePercent"),
        matchCarbToleranceGrams: value("matchCarbToleranceGrams"),
      });
      editedEnabled = undefined;
      edited = {};
      toast.success("Match settings saved");
    } catch (err) {
      saveError = describeSubmitError(err, SAVE_FALLBACK);
    } finally {
      isSaving = false;
    }
  }
</script>

{#snippet numberField(
  id: string,
  label: string,
  field: Field,
  range: { min?: number; max?: number },
  help: string
)}
  <div class="space-y-2">
    <Label for={id}>{label}</Label>
    <Input
      {id}
      type="number"
      step="1"
      min={range.min}
      max={range.max}
      value={Number.isNaN(value(field)) ? "" : value(field)}
      disabled={isSaving}
      oninput={(event) => read(field, event.currentTarget.value)}
      aria-invalid={!isValid(field)}
      class="w-full @md:w-40"
    />
    <p class="text-xs text-muted-foreground">
      {help}
      {#if range.min !== undefined && range.max !== undefined}
        Enter a whole number from {range.min} to {range.max}.
      {/if}
    </p>
  </div>
{/snippet}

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
          disabled={isSaving}
          onCheckedChange={(checked: boolean) => (editedEnabled = checked)}
        />
      </div>

      {@render numberField(
        "myfitnesspal-match-window",
        "Match window in minutes",
        "matchTimeWindowMinutes",
        windowBounds,
        "A meal and a treatment can match when they are this many minutes apart or less."
      )}
      {@render numberField(
        "myfitnesspal-match-percent",
        "Carb tolerance in percent",
        "matchCarbTolerancePercent",
        percentBounds,
        "A meal and a treatment can match when their carbs differ by this percent or less. A match needs only one of the two carb tolerances."
      )}
      {@render numberField(
        "myfitnesspal-match-grams",
        "Carb tolerance in grams",
        "matchCarbToleranceGrams",
        gramsBounds,
        "A meal and a treatment can match when their carbs differ by this many grams or less. A match needs only one of the two carb tolerances."
      )}

      {#if saveError}
        <Alert.Root
          variant="destructive"
          data-testid="myfitnesspal-matching-save-error"
        >
          <AlertTriangle class="h-4 w-4" />
          <Alert.Description>{saveError}</Alert.Description>
        </Alert.Root>
      {/if}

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
  </CardContent>
</Card>
