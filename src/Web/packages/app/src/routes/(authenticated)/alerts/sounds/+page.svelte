<script lang="ts">
  import { goto } from "$app/navigation";
  import { resolve } from "$app/paths";
  import { Button } from "#lib/components/ui/button/index.js";
  import CustomSoundUpload from "#lib/components/settings/CustomSoundUpload.svelte";
  import ArrowLeft from "@lucide/svelte/icons/arrow-left";
  import Volume2 from "@lucide/svelte/icons/volume-2";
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
        Add, play, and delete sounds here. Alert rules cannot use them at this
        time.
      </p>
    </div>
  </div>

  <CustomSoundUpload />
</div>
