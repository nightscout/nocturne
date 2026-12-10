<script lang="ts">
  import { resolve } from "$app/paths";
  import { DropSurface } from "water-ui";
  import ChevronRight from "@lucide/svelte/icons/chevron-right";
  import Check from "@lucide/svelte/icons/check";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import { SetupHubItemState, type SetupHubItem } from "#lib/api/index.js";
  import { setupHubItems } from "#lib/setup-hub/items.svelte.js";
  import type { PatientVoice } from "#lib/onboarding/patient-voice.svelte.js";
  import TherapySettingGapList from "#lib/setup-hub/TherapySettingGapList.svelte";

  let { item, voice }: { item: SetupHubItem; voice: PatientVoice } = $props();

  const view = $derived(setupHubItems()[item.key!]);
  const done = $derived(item.state === SetupHubItemState.Done);
</script>

<!-- A done item stays plain; an open one paints under the pointer. -->
<DropSurface
  as="a"
  href={resolve("/(unauthenticated)/setup/(guided)/[item]", { item: view.slug })}
  name={view.slug}
  palette={view.palette}
  shown={done ? false : undefined}
  data-testid="hub-item-{view.slug}"
  data-state={item.state}
  class="group block transition-colors hover:bg-accent/50"
  contentClass="grid grid-cols-[auto_1fr_auto] items-center gap-4 px-6 py-4"
>
  <view.icon
    data-drop-obstacle
    class="h-5 w-5 {item.state === SetupHubItemState.NotForMe
      ? 'text-muted-foreground'
      : 'text-primary'}"
  />
  <span class="flex min-w-0 flex-col gap-0.5">
    <span data-drop-obstacle class="text-sm font-medium">{view.title}</span>
    <span data-drop-obstacle class="text-sm text-muted-foreground">
      {view.description(voice)}
    </span>
    {#if item.gaps?.length}
      <TherapySettingGapList
        gaps={item.gaps}
        data-drop-obstacle
        class="text-sm text-muted-foreground"
      />
    {/if}
  </span>
  <span class="flex items-center gap-2">
    {#if done}
      <Badge variant="success"><Check />Done</Badge>
    {:else if item.state === SetupHubItemState.NotForMe}
      <Badge variant="outline">Not for me</Badge>
    {/if}
    <ChevronRight class="h-4 w-4 text-muted-foreground" />
  </span>
</DropSurface>
