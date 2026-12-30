<script lang="ts">
  import { page } from "$app/state";
  import { goto } from "$app/navigation";
  import { resolve } from "$app/paths";
  import { Button } from "#lib/components/ui/button/index.js";
  import ChevronLeft from "@lucide/svelte/icons/chevron-left";
  import ConnectorSetup from "#lib/components/connectors/ConnectorSetup.svelte";
  import { getMyPermissions } from "#lib/api/generated/myPermissions.generated.remote.js";
  import { canChangeTenantSettings } from "#lib/authorization/tenant-settings.js";
  import { canSetUpConnectors } from "#lib/authorization/connector-setup.js";
  import HealthSourceNote from "#lib/components/connectors/HealthSourceNote.svelte";
  import OuraImportCard from "#lib/components/connectors/OuraImportCard.svelte";
  import ReadOnlyNotice from "#lib/components/settings/ReadOnlyNotice.svelte";
  import HomeAssistantSteps from "./HomeAssistantSteps.svelte";
  import MyFitnessPalMatchingCard from "./MyFitnessPalMatchingCard.svelte";
  import RepullHistoryCard from "./RepullHistoryCard.svelte";
  import { canRepullHistory, REPULL_HISTORY_ID } from "./repull-history.js";
  import type { AvailableConnector } from "@nocturne/api-client";

  const connectorName = $derived(page.params.connector);
  const isHomeAssistant = $derived(connectorName?.toLowerCase() === "homeassistant");
  // Oura has no sync to enable, configure or repeat: its data arrives as an uploaded export.
  const isOura = $derived(connectorName?.toLowerCase() === "oura");
  const isMyFitnessPal = $derived(connectorName?.toLowerCase() === "myfitnesspal");
  const permissionsQuery = getMyPermissions();
  const canManage = $derived(
    canChangeTenantSettings(
      permissionsQuery.current?.scopes,
      permissionsQuery.current?.refusedAsDemoSubject
    )
  );
  const canSetUp = $derived(
    canSetUpConnectors(
      permissionsQuery.current?.scopes,
      permissionsQuery.current?.refusedAsDemoSubject
    )
  );
</script>

<svelte:head>
  <title>{connectorName} - Connectors - Settings - Nocturne</title>
</svelte:head>

<div class="@container container mx-auto p-3 @md:p-6 max-w-3xl space-y-6">
  <div>
    <Button variant="ghost" size="sm" href="/settings/connectors" class="-ml-2 mb-4">
      <ChevronLeft class="h-4 w-4" />
      Back to connectors
    </Button>
  </div>

  <ConnectorSetup
    connectorId={connectorName}
    showToggle={!isOura}
    showConfiguration={!isOura}
    showDangerZone
    showCapabilities={!isOura}
    primaryAction="save-only"
    historyCardId={
      canRepullHistory(page.data.effectivePermissions ?? []) ? REPULL_HISTORY_ID : null
    }
    showEnvVarHints={page.data.isPlatformAdmin === true}
    onCancel={() => goto(resolve("settings/connectors"))}
  >
    {#snippet extras({ connector }: { connector: AvailableConnector })}
      {#if connector.dataSourceId}
        <HealthSourceNote dataSource={connector.dataSourceId} />
      {/if}
      {#if isOura && canManage && connectorName}
        <OuraImportCard connectorId={connectorName} />
      {:else if isOura && canSetUp && !canManage}
        <ReadOnlyNotice data-testid="oura-import-read-only">
          Only members who can manage this site's settings can import Oura data.
        </ReadOnlyNotice>
      {:else if connector.id && !isOura}
        <RepullHistoryCard connectorId={connector.id} />
      {/if}

      {#if isMyFitnessPal && canManage}
        <MyFitnessPalMatchingCard />
      {:else if isMyFitnessPal && permissionsQuery.current}
        <ReadOnlyNotice data-testid="myfitnesspal-matching-read-only">
          Only members who can manage this site's settings can change meal matching.
        </ReadOnlyNotice>
      {/if}

      {#if isHomeAssistant}
        <HomeAssistantSteps />
      {/if}
    {/snippet}
  </ConnectorSetup>
</div>
