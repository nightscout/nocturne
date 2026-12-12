<script lang="ts">
  import type { AlarmProfileConfiguration } from "#lib/api/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import { Switch } from "#lib/components/ui/switch/index.js";
  import * as Select from "#lib/components/ui/select/index.js";
  import {
    Card,
    CardContent,
    CardDescription,
    CardHeader,
    CardTitle,
  } from "#lib/components/ui/card/index.js";
  import { vibrationPatternOptions } from "./vibration-pattern-labels.svelte";

  interface Props {
    profiles: AlarmProfileConfiguration[];
    /** The profile the server plays for each urgency that has no stored profile. */
    defaults: AlarmProfileConfiguration[];
    canWrite: boolean;
    saving: boolean;
    loadError: string | null;
    onSave: (profile: AlarmProfileConfiguration) => Promise<unknown>;
  }

  let { profiles, defaults, canWrite, saving, loadError, onSave }: Props = $props();

  const rows = $derived([
    ...profiles.map((profile) => ({ profile, isDefault: false })),
    ...defaults.map((profile) => ({ profile, isDefault: true })),
  ]);

  const patterns = $derived(vibrationPatternOptions());

  /** The server vibrates a stored `customPattern` before the named one, so a chosen name drops it. */
  function withPattern(profile: AlarmProfileConfiguration, pattern: string) {
    const { customPattern: _stored, ...vibration } = profile.vibration ?? {};
    return { ...profile, vibration: { ...vibration, pattern } };
  }

  /** A name the server does not hold vibrates the sound's pattern, as the first option does. */
  function patternOf(profile: AlarmProfileConfiguration) {
    return patterns.find((p) => p.value === profile.vibration?.pattern) ?? patterns[0];
  }
</script>

<Card>
  <CardHeader>
    <CardTitle>Profiles</CardTitle>
    <CardDescription>
      A profile that Nocturne supplies is saved as your own profile when you change it.
    </CardDescription>
  </CardHeader>
  <CardContent class="space-y-6">
    {#if loadError}
      <p class="text-sm text-destructive">
        The default profiles did not load: {loadError}
      </p>
    {/if}
    {#each rows as { profile, isDefault } (profile.id)}
      <div class="space-y-3">
        <div>
          <p class="font-medium">{profile.name}</p>
          {#if isDefault}
            <p class="text-xs text-muted-foreground">Default profile</p>
          {/if}
        </div>
        <div class="flex items-center justify-between gap-3">
          <Label for="override-{profile.id}">Sound and vibration during Do not disturb</Label>
          <Switch
            id="override-{profile.id}"
            aria-label="Sound and vibration during Do not disturb, {profile.name}"
            checked={profile.overrideQuietHours ?? false}
            disabled={!canWrite || saving}
            onCheckedChange={(on: boolean) => onSave({ ...profile, overrideQuietHours: on })}
          />
        </div>
        <div class="flex items-center justify-between gap-3">
          <Label for="contacts-{profile.id}">Show emergency contacts</Label>
          <Switch
            id="contacts-{profile.id}"
            aria-label="Show emergency contacts, {profile.name}"
            checked={profile.visual?.showEmergencyContacts ?? false}
            disabled={!canWrite || saving}
            onCheckedChange={(on: boolean) =>
              onSave({
                ...profile,
                visual: { ...profile.visual, showEmergencyContacts: on },
              })}
          />
        </div>
        <div class="flex items-center justify-between gap-3">
          <Label for="pattern-{profile.id}">Vibration pattern</Label>
          <Select.Root
            type="single"
            value={patternOf(profile).value}
            disabled={!canWrite || saving}
            onValueChange={(pattern) => onSave(withPattern(profile, pattern))}
          >
            <Select.Trigger
              id="pattern-{profile.id}"
              aria-label="Vibration pattern, {profile.name}"
              class="w-48"
            >
              {patternOf(profile).label}
            </Select.Trigger>
            <Select.Content>
              {#each patterns as option (option.value)}
                <Select.Item value={option.value} label={option.label} />
              {/each}
            </Select.Content>
          </Select.Root>
        </div>
      </div>
    {:else}
      {#if !loadError}
        <p class="text-sm text-muted-foreground">There are no profiles.</p>
      {/if}
    {/each}
  </CardContent>
</Card>
