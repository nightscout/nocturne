<script lang="ts">
  import { goto } from "$app/navigation";
  import { resolve } from "$app/paths";
  import { page } from "$app/state";
  import { satisfiesScope } from "#lib/authorization/scopes.js";
  import {
    getAlarmConfiguration,
    getEffectiveAlarm,
    saveAlarmConfiguration,
    addOrUpdateAlarmProfile,
  } from "#lib/api/generated/uiSettings.generated.remote.js";
  import { remoteErrorMessage } from "#lib/api/remote-error.js";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import {
    AlarmUrgency,
    type AlarmProfileConfiguration,
    type EmergencyContactConfig,
    type UserAlarmConfiguration,
  } from "#lib/api/index.js";
  import { UserAlarmConfigurationSchema } from "@nocturne/api-client/schemas";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import { Switch } from "#lib/components/ui/switch/index.js";
  import {
    Card,
    CardContent,
    CardDescription,
    CardHeader,
    CardTitle,
  } from "#lib/components/ui/card/index.js";
  import InAppAlarmContacts from "#lib/components/alerts/in-app-alarm/InAppAlarmContacts.svelte";
  import InAppAlarmProfiles from "#lib/components/alerts/in-app-alarm/InAppAlarmProfiles.svelte";
  import ArrowLeft from "@lucide/svelte/icons/arrow-left";
  import BellRing from "@lucide/svelte/icons/bell-ring";
  import TriangleAlert from "@lucide/svelte/icons/triangle-alert";

  const canWrite = $derived(
    satisfiesScope(page.data.effectivePermissions ?? [], "alerts.readwrite")
  );

  const configQuery = getAlarmConfiguration();
  const urgentQuery = getEffectiveAlarm({ urgency: AlarmUrgency.Urgent });
  const warningQuery = getEffectiveAlarm({ urgency: AlarmUrgency.Warning });

  const config = $derived(configQuery.current);
  const stored = $derived(config?.profiles ?? []);
  const defaults = $derived(
    [urgentQuery.current, warningQuery.current]
      .filter((alarm) => alarm && !alarm.hasStoredProfile)
      .map((alarm) => alarm?.profile)
      .filter(
        (profile): profile is AlarmProfileConfiguration =>
          !!profile && !stored.some((s) => s.id === profile.id)
      )
  );
  const defaultsError = $derived(urgentQuery.error ?? warningQuery.error);

  const volumeSchema = UserAlarmConfigurationSchema.shape.globalVolume.unwrap();
  const volumeMin = volumeSchema.minValue ?? 0;
  const volumeMax = volumeSchema.maxValue ?? 100;

  let saving = $state(false);
  let error = $state<string | null>(null);
  let volumeDraft = $state<string | null>(null);
  const volumeText = $derived(
    volumeDraft ?? String(config?.globalVolume ?? "")
  );

  async function run(save: () => Promise<unknown>): Promise<boolean> {
    saving = true;
    error = null;
    try {
      await save();
      return true;
    } catch (e) {
      error = describeSubmitError(e, "The settings were not saved");
      return false;
    } finally {
      saving = false;
    }
  }

  function saveConfig(
    current: UserAlarmConfiguration,
    change: Partial<UserAlarmConfiguration>
  ) {
    return run(() => saveAlarmConfiguration({ ...current, ...change }));
  }

  function saveProfile(profile: AlarmProfileConfiguration) {
    return run(() => addOrUpdateAlarmProfile(profile));
  }

  function saveContacts(
    current: UserAlarmConfiguration,
    emergencyContacts: EmergencyContactConfig[]
  ) {
    return saveConfig(current, { emergencyContacts });
  }

  async function commitVolume(current: UserAlarmConfiguration) {
    const parsed = volumeSchema.safeParse(
      volumeText.trim() === "" ? Number.NaN : Number(volumeText)
    );
    if (!parsed.success) {
      error = `Enter a whole number from ${volumeMin} to ${volumeMax}.`;
      return;
    }
    if (parsed.data === current.globalVolume) {
      volumeDraft = null;
      return;
    }
    if (await saveConfig(current, { globalVolume: parsed.data })) {
      volumeDraft = null;
    }
  }
</script>

<svelte:head>
  <title>In-app alarm · Alerts · Nocturne</title>
</svelte:head>

<div class="@container container mx-auto max-w-3xl p-3 @md:p-6 space-y-6">
  <div class="flex items-center gap-3">
    <Button
      type="button"
      variant="ghost"
      size="icon"
      onclick={() => goto(resolve("alerts"))}
      aria-label="Back to alerts"
    >
      <ArrowLeft class="h-4 w-4" />
    </Button>
    <div>
      <h1 class="text-2xl font-bold tracking-tight flex items-center gap-2">
        <BellRing class="h-5 w-5" /> In-app alarm
      </h1>
      <p class="text-sm text-muted-foreground">
        The alarm that shows in Nocturne when a glucose alert is raised.
      </p>
    </div>
  </div>

  {#if configQuery.error}
    <Card variant="destructive">
      <CardContent class="flex items-center gap-3">
        <TriangleAlert class="h-5 w-5 text-destructive" />
        <div>
          <p class="font-medium">The alarm settings did not load</p>
          <p class="text-sm text-muted-foreground">
            {remoteErrorMessage(configQuery.error, "Unknown error")}
          </p>
        </div>
      </CardContent>
    </Card>
  {:else if config}
    {#if !canWrite}
      <p class="rounded-md border p-3 text-sm text-muted-foreground">
        You can see these settings but you cannot change them. Changing them
        needs the alerts.readwrite permission.
      </p>
    {/if}

    {#if error}
      <p
        role="alert"
        class="rounded-md border border-destructive/40 bg-destructive/5 p-3 text-sm text-destructive"
      >
        {error}
      </p>
    {/if}

    <Card>
      <CardHeader>
        <CardTitle>Alarm</CardTitle>
        <CardDescription>Each change saves when you make it.</CardDescription>
      </CardHeader>
      <CardContent class="space-y-4">
        <div class="flex items-center justify-between gap-3">
          <Label for="alarm-enabled">In-app alarm</Label>
          <Switch
            id="alarm-enabled"
            checked={config.enabled ?? true}
            disabled={!canWrite || saving}
            onCheckedChange={(on: boolean) =>
              saveConfig(config, { enabled: on })}
          />
        </div>
        {#if config.enabled === false}
          <p class="text-sm text-muted-foreground">
            The alarm is off. The in-app alarm does not show at all.
          </p>
        {/if}
        <div class="flex items-center justify-between gap-3">
          <Label for="alarm-sound">Sound</Label>
          <Switch
            id="alarm-sound"
            checked={config.soundEnabled ?? true}
            disabled={!canWrite || saving}
            onCheckedChange={(on: boolean) =>
              saveConfig(config, { soundEnabled: on })}
          />
        </div>
        <div class="space-y-1">
          <div class="flex items-center justify-between gap-3">
            <Label for="alarm-vibration">Vibration</Label>
            <Switch
              id="alarm-vibration"
              checked={config.vibrationEnabled ?? true}
              disabled={!canWrite || saving}
              onCheckedChange={(on: boolean) =>
                saveConfig(config, { vibrationEnabled: on })}
            />
          </div>
          <p class="text-xs text-muted-foreground">
            Vibration works when the sound is off.
          </p>
        </div>
        <div class="space-y-2">
          <Label for="alarm-volume">Global volume</Label>
          <Input
            id="alarm-volume"
            type="number"
            inputmode="numeric"
            min={volumeMin}
            max={volumeMax}
            step="1"
            class="w-28"
            value={volumeText}
            disabled={!canWrite || saving}
            oninput={(e: Event & { currentTarget: HTMLInputElement }) =>
              (volumeDraft = e.currentTarget.value)}
            onchange={() => commitVolume(config)}
          />
          <p class="text-xs text-muted-foreground">
            A number from {volumeMin} to {volumeMax}. Each profile plays at its
            own volume multiplied by this number as a percentage. 0 makes the
            alarm silent, as Sound off does.
          </p>
        </div>
      </CardContent>
    </Card>

    <InAppAlarmContacts
      contacts={config.emergencyContacts ?? []}
      {canWrite}
      {saving}
      onChange={(contacts) => saveContacts(config, contacts)}
    />

    <InAppAlarmProfiles
      profiles={stored}
      {defaults}
      {canWrite}
      {saving}
      loadError={defaultsError
        ? remoteErrorMessage(defaultsError, "Unknown error")
        : null}
      onSave={saveProfile}
    />
  {/if}
</div>
