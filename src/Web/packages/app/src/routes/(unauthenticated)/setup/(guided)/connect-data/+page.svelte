<script lang="ts">
  import { onMount } from "svelte";
  import { goto } from "$app/navigation";
  import { page } from "$app/state";
  import { isHandedOffSession } from "#lib/components/auth/handed-off-session.js";
  import { resolve } from "$app/paths";
  import {
    getUploaderApps,
    getUploaderSetup,
    getActiveDataSources,
    getServicesOverview,
  } from "#lib/api/generated/services.generated.remote.js";
  import { remoteErrorMessage } from "#lib/api/remote-error.js";
  import { CONNECTOR_SOURCES } from "@nocturne/api-client/data-sources";
  import type {
    UploaderApp,
    UploaderSetupResponse,
    AvailableConnector,
  } from "@nocturne/api-client";
  import ConnectorSetup from "#lib/components/connectors/ConnectorSetup.svelte";
  import DataSourceSelectionView from "#lib/components/connectors/DataSourceSelectionView.svelte";
  import UploaderSetupView from "#lib/components/connectors/UploaderSetupView.svelte";
  import { fresh } from "#lib/api/fresh-query.js";
  import { connectedSources, planParts } from "#lib/setup-plan/plan-marks.js";
  import PlanBadge from "#lib/setup-plan/PlanBadge.svelte";
  import { guidePlan } from "#lib/setup-plan/guide-plan.svelte.js";

  const handedOff = $derived(isHandedOffSession());

  type ViewState = "selection" | "connector" | "uploader";
  let viewState = $state<ViewState>("selection");

  let selectedConnectorId = $state<string | null>(null);
  let selectedApp = $state<UploaderApp | null>(null);
  let setupResponse = $state<UploaderSetupResponse | null>(null);

  const uploaderAppsQuery = getUploaderApps();
  const dataSourcesQuery = getActiveDataSources();
  const overviewQuery = getServicesOverview();

  const planned = $derived<ReadonlySet<string>>(
    new Set(
      planParts(guidePlan.accepted, {
        stage: "hub",
        connected: connectedSources(
          overviewQuery.current?.availableConnectors ?? [],
          dataSourcesQuery.current ?? []
        ),
      }).marked
    )
  );

  function selectConnector(connector: AvailableConnector) {
    selectedConnectorId = connector.id ?? null;
    viewState = "connector";
  }

  async function selectApp(app: UploaderApp) {
    selectedApp = app;
    viewState = "uploader";

    try {
      const result = app.id ? await fresh(getUploaderSetup(app.id)) : null;
      setupResponse = result ?? null;
    } catch {
      // The view renders its own "no setup available" state from a null response,
      // and there is nowhere on this step to put a reason.
      setupResponse = null;
    }
  }

  function backToSelection() {
    selectedApp = null;
    setupResponse = null;
    selectedConnectorId = null;
    viewState = "selection";
  }

  /**
   * The source that a link of the plan asked for. It is not in the address. When the apps cannot be
   * read, the list says so.
   */
  onMount(async () => {
    const wanted = page.state.connectSource;
    if (CONNECTOR_SOURCES.some(({ id }) => id === wanted)) selectConnector({ id: String(wanted) });
    else if (wanted && !handedOff) {
      const app = (await uploaderAppsQuery.then(undefined, () => undefined))?.find(
        ({ id }) => id === wanted
      );
      if (app && viewState === "selection") await selectApp(app);
    }
  });

  // The item is done at the first reading, which the hub checks; a saved source is not yet one.
  const backToHub = () => goto(resolve("setup"));
</script>

{#if viewState !== "selection" && planned.has(selectedConnectorId ?? selectedApp?.id ?? "")}
  <div class="mb-4"><PlanBadge /></div>
{/if}
{#if viewState === "selection"}
  <svelte:boundary>
    {#snippet pending()}
      <DataSourceSelectionView
        connectors={[]}
        uploaderApps={[]}
        dataSources={[]}
        isLoading={true}
        loadError={null}
        onSelectConnector={() => {}}
        onSelectUploader={() => {}}
        onSkip={backToHub}
      />
    {/snippet}
    {#snippet failed(error)}
      <DataSourceSelectionView
        connectors={[]}
        uploaderApps={[]}
        dataSources={[]}
        isLoading={false}
        loadError={remoteErrorMessage(error, "Failed to load data sources")}
        onSelectConnector={() => {}}
        onSelectUploader={() => {}}
        onSkip={backToHub}
      />
    {/snippet}

    {@const uploaderApps = (await uploaderAppsQuery) ?? []}
    {@const dataSources = (await dataSourcesQuery) ?? []}
    {@const overview = await overviewQuery}
    {@const connectors = (overview?.availableConnectors ?? []).filter(
      (c) => c.id?.toLowerCase() !== "nightscout"
    )}

    <DataSourceSelectionView
      {connectors}
      {uploaderApps}
      {dataSources}
      {planned}
      isLoading={false}
      loadError={null}
      onSelectConnector={(id) => {
        const connector = connectors.find((c) => c.id === id);
        if (connector) selectConnector(connector);
      }}
      onSelectUploader={selectApp}
      onSkip={backToHub}
      signInRequiredForApps={handedOff}
    />
  </svelte:boundary>
{:else if viewState === "connector"}
  <ConnectorSetup
    connectorId={selectedConnectorId ?? undefined}
    onComplete={backToHub}
    onCancel={backToSelection}
    variant="setup"
    showToggle={false}
    showDangerZone={false}
    primaryAction="save-and-finish"
  />
{:else if viewState === "uploader"}
  <UploaderSetupView
    app={selectedApp}
    {setupResponse}
    onBack={backToSelection}
    onConnected={backToHub}
    continueLabel="Back to setup"
  />
{/if}
