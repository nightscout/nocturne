<script lang="ts">
  import { resolve } from "$app/paths";
  import { DropSurface } from "water-ui";
  import ChevronRight from "@lucide/svelte/icons/chevron-right";
  import Check from "@lucide/svelte/icons/check";
  import TriangleAlert from "@lucide/svelte/icons/triangle-alert";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import { SetupHubItemState, type SetupHubItem } from "#lib/api/index.js";
  import { alertsProblemLabel, alertsProblemText } from "#lib/setup-hub/alerts-problem.svelte.js";
  import { setupHubItems } from "#lib/setup-hub/items.svelte.js";
  import type { PatientVoice } from "#lib/onboarding/patient-voice.svelte.js";
  import PlanBadge from "#lib/setup-plan/PlanBadge.svelte";
  import TherapySettingGapList from "#lib/setup-hub/TherapySettingGapList.svelte";

  interface Props {
    item: SetupHubItem;
    voice: PatientVoice;
    /** The person's plan has something in it. */
    planned?: boolean;
  }

  let { item, voice, planned = false }: Props = $props();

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
    {#if planned}
      <span data-drop-obstacle class="mt-1"><PlanBadge /></span>
    {/if}
    {#if item.alertsProblem}
      <span data-drop-obstacle class="text-sm text-warning" data-testid="alerts-problem">
        {alertsProblemText(item.alertsProblem)}
      </span>
    {/if}
    {#if item.gaps?.length}
      <TherapySettingGapList
        gaps={item.gaps}
        data-drop-obstacle
        class="text-sm text-muted-foreground"
      />
    {/if}
  </span>
  <span class="flex items-center gap-2">
    {#if item.alertsProblem}
      <Badge variant="warning"><TriangleAlert />{alertsProblemLabel(item.alertsProblem)}</Badge>
    {:else if done}
      <Badge variant="success"><Check />Done</Badge>
    {:else if item.state === SetupHubItemState.NotForMe}
      <Badge variant="outline">Not for me</Badge>
    {/if}
    <ChevronRight class="h-4 w-4 text-muted-foreground" />
  </span>
</DropSurface>
