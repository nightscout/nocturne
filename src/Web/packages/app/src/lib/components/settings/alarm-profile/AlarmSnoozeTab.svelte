<script lang="ts">
  import { Badge } from "#lib/components/ui/badge/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import {
    Select,
    SelectContent,
    SelectItem,
    SelectTrigger,
  } from "#lib/components/ui/select/index.js";
  import Timer from "@lucide/svelte/icons/timer";
  import { resolve } from "$app/paths";
  import type { AlarmProfileConfiguration } from "#lib/types/alarm-profile.js";

  interface Props {
    profile: AlarmProfileConfiguration;
  }

  let { profile = $bindable() }: Props = $props();

  function addSnoozeOption(minutes: number) {
    if (!profile.snooze.options.includes(minutes)) {
      profile.snooze.options = [
        ...profile.snooze.options,
        minutes,
      ].sort((a, b) => a - b);
    }
  }

  function removeSnoozeOption(minutes: number) {
    profile.snooze.options = profile.snooze.options.filter(
      (m) => m !== minutes
    );
  }
</script>

<div class="space-y-6 @container">
  <div class="space-y-4">
    <h4 class="font-medium flex items-center gap-2">
      <Timer class="h-4 w-4" />
      Snooze settings
    </h4>

    <div class="grid gap-4 @sm:grid-cols-2">
      <div class="space-y-2">
        <Label>Default snooze</Label>
        <div class="flex items-center gap-2">
          <Input
            type="number"
            bind:value={profile.snooze.defaultMinutes}
            class="w-24"
            min="1"
          />
          <span class="text-sm text-muted-foreground">minutes</span>
        </div>
      </div>
      <div class="space-y-2">
        <Label>Maximum snooze</Label>
        <div class="flex items-center gap-2">
          <Input
            type="number"
            bind:value={profile.snooze.maxMinutes}
            class="w-24"
            min="1"
          />
          <span class="text-sm text-muted-foreground">minutes</span>
        </div>
      </div>
    </div>

    <div class="space-y-2">
      <Label>Quick snooze options</Label>
      <div class="flex flex-wrap gap-2">
        {#each profile.snooze.options as minutes, i (i)}
          <Badge
            variant="secondary"
            onremove={() => removeSnoozeOption(minutes)}
            removeLabel="Remove {minutes} minute snooze"
          >
            {minutes}m
          </Badge>
        {/each}
        <Select
          type="single"
          onValueChange={(value) => {
            if (value) addSnoozeOption(parseInt(value));
          }}
        >
          <SelectTrigger size="sm" class="w-24">
            <span class="text-sm">+ Add</span>
          </SelectTrigger>
          <SelectContent>
            {#each [1, 2, 5, 10, 15, 20, 30, 45, 60, 90, 120] as min (min)}
              <SelectItem value={min.toString()}>{min} min</SelectItem>
            {/each}
          </SelectContent>
        </Select>
      </div>
    </div>
  </div>

  <p class="text-sm text-muted-foreground">
    The alert rule sets how often an alert repeats.
    <a href={resolve("/(authenticated)/alerts")} class="underline">
      Change the repeat in the alert rule
    </a>
  </p>
</div>
