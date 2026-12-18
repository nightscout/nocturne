<script lang="ts">
  import { goto } from "$app/navigation";
  import { resolve } from "$app/paths";
  import { Button } from "#lib/components/ui/button/index.js";
  import CustomSoundUpload from "#lib/components/settings/CustomSoundUpload.svelte";
  import { missingSoundNotice } from "#lib/audio/alarm-sound-labels.svelte.js";
  import { trackMissingSounds } from "#lib/audio/missing-sounds.svelte.js";
  import { useAlarmProfiles } from "#lib/components/alerts/in-app-alarm/alarm-profiles.svelte.js";
  import ArrowLeft from "@lucide/svelte/icons/arrow-left";
  import Volume2 from "@lucide/svelte/icons/volume-2";

  const alarmProfiles = useAlarmProfiles();
  let soundsVersion = $state(0);
  const missing = trackMissingSounds(
    () => alarmProfiles.all.map((profile) => profile.audio?.soundId),
    () => soundsVersion
  );
  const profilesWithMissingSound = $derived(
    alarmProfiles.all.filter((profile) => missing.isMissing(profile.audio?.soundId))
  );
</script>

<svelte:head>
  <title>Sounds · Alerts · Nocturne</title>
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
        <Volume2 class="h-5 w-5" /> Sounds
      </h1>
      <p class="text-sm text-muted-foreground">
        Add, play, and delete sounds here. Alarm profiles can use these sounds on this browser.
      </p>
    </div>
  </div>

  {#if profilesWithMissingSound.length > 0}
    <div class="space-y-2 rounded-md border p-3">
      {#each profilesWithMissingSound as profile (profile.id)}
        <div>
          <p class="font-medium">{profile.name}</p>
          <p class="text-sm text-destructive">{missingSoundNotice()}</p>
        </div>
      {/each}
    </div>
  {/if}

  <CustomSoundUpload profiles={alarmProfiles.all} onChange={() => soundsVersion++} />
</div>
