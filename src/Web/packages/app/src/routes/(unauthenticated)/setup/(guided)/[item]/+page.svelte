<script lang="ts">
  import ArrowRight from "@lucide/svelte/icons/arrow-right";
  import { Button } from "#lib/components/ui/button/index.js";
  import { getSetupHub } from "#lib/api/generated/setupHubs.generated.remote.js";
  import { SetupHubItemKey } from "#lib/api/index.js";
  import { setupHubItems } from "#lib/setup-hub/items.svelte.js";
  import TherapySettingGapList from "#lib/setup-hub/TherapySettingGapList.svelte";
  import type { PageData } from "./$types";

  let { data }: { data: PageData } = $props();

  const view = $derived(setupHubItems()[data.item]);
  const hubQuery = getSetupHub();
  const hubItem = $derived(hubQuery.current?.items?.find((i) => i.key === data.item));
</script>

<div class="flex flex-col items-start gap-4">
  {#if data.item === SetupHubItemKey.TherapySettingsIncomplete}
    {#if hubItem?.gaps?.length}
      <p class="text-sm leading-relaxed text-muted-foreground">
        Nocturne cannot calculate some values because these settings are missing. A line can have a
        link to the page for the setting or to the therapy profile. This item goes away when no
        setting is missing.
      </p>
      <TherapySettingGapList gaps={hubItem.gaps} linked class="flex flex-col gap-2 text-sm" />
    {:else if hubQuery.current}
      <p
        class="text-sm leading-relaxed text-muted-foreground"
        data-testid="no-therapy-setting-missing"
      >
        No therapy setting is missing.
      </p>
    {/if}
  {:else}
    <p class="text-sm leading-relaxed text-muted-foreground">
      A guided version of this step is on its way. Until then, you can set it up on its settings
      page. It is marked done here once it is working.
    </p>
    <Button href={view.settingsHref}>
      Open settings
      <ArrowRight class="h-4 w-4" />
    </Button>
  {/if}
</div>
