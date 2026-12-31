<script lang="ts">
  import { createMessageState } from "#lib/hooks/message-state.svelte.js";
  import { untrack, type Snippet } from "svelte";
  import type { AvailableConnector } from "@nocturne/api-client";
  import {
    getAllConnectorStatus,
    getConfiguration as getConnectorConfiguration,
    getSchema as getConnectorSchema,
    getEffectiveConfiguration as getConnectorEffectiveConfig,
    setActive as setConnectorActive,
    getPeople as getConnectorPeople,
  } from "#lib/api/generated/configurations.generated.remote.js";
  import {
    normalizeConnectorJsonSchema,
    type JsonSchema,
  } from "#lib/utils/connector-json-schema.js";
  import {
    saveConfiguration,
    saveSecrets,
  } from "#lib/api/generated/configurations.generated.remote.js";
  import {
    getServicesOverview,
    getConnectorCapabilities,
    getConnectorDataSummary,
  } from "#lib/api/generated/services.generated.remote.js";
  import { getMyPermissions } from "#lib/api/generated/myPermissions.generated.remote.js";
  import { canChangeTenantSettings } from "#lib/authorization/tenant-settings.js";
  import { canSetUpConnectors } from "#lib/authorization/connector-setup.js";
  import { satisfiesScope } from "#lib/authorization/scopes.js";
  import { describeSubmitError, errorFields } from "#lib/forms/submit-error.js";
  import {
    addressesToApprove,
    addressHost,
    privateAddressMessages,
  } from "#lib/connectors/private-address.svelte.js";
  import { ConfirmDialog } from "#lib/components/ui/confirm-dialog/index.js";
  import { confirmIdentity } from "#lib/components/auth/confirm-identity.svelte.js";
  import SignInGate from "#lib/components/auth/SignInGate.svelte";
  import { isHandedOffSession } from "#lib/components/auth/handed-off-session.js";
  import MessageBanner from "#lib/forms/MessageBanner.svelte";
  import {
    Card,
    CardContent,
    CardDescription,
    CardHeader,
    CardTitle,
  } from "#lib/components/ui/card/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import { Switch } from "#lib/components/ui/switch/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import ConnectorConfigForm from "#lib/components/settings/ConnectorConfigForm.svelte";
  import CareLinkConnectPanel from "#lib/components/connectors/CareLinkConnectPanel.svelte";
  import SettingsPageSkeleton from "#lib/components/settings/SettingsPageSkeleton.svelte";
  import ReadOnlyNotice from "#lib/components/settings/ReadOnlyNotice.svelte";

  import AlertCircle from "@lucide/svelte/icons/circle-alert";
  import ExternalLink from "@lucide/svelte/icons/external-link";
  import Clock from "@lucide/svelte/icons/clock";
  import Info from "@lucide/svelte/icons/info";
  import { formatMediumDate } from "#lib/utils/formatting.js";
  import { accessEndDate } from "#lib/components/members/access-end.js";
  import ConnectorSelectionGrid from "#lib/components/connectors/ConnectorSelectionGrid.svelte";
  import { EmptyState } from "#lib/components/shared/index.js";
  import MyLifeEndingNotice from "#lib/components/connectors/MyLifeEndingNotice.svelte";
  import GlookoModeNotice from "#lib/components/connectors/GlookoModeNotice.svelte";
  import TidepoolFingerSticksNotice from "#lib/components/connectors/TidepoolFingerSticksNotice.svelte";
  import ConnectorDangerZone from "#lib/components/connectors/ConnectorDangerZone.svelte";
  import HistoryReach from "#lib/components/connectors/HistoryReach.svelte";
  import { resolve } from "$app/paths";
  import * as Alert from "#lib/components/ui/alert/index.js";
  import { retainQuery } from "#lib/api/retain-query.svelte.js";

  interface Props {
    /** Pre-select a specific connector (skips selection grid) */
    connectorId?: string;
    /** Called once a setup-mode save (and the activation that follows it) succeeds. */
    onComplete?: () => void;
    /** Called on back/cancel */
    onCancel?: () => void;
    /** Show enable/disable toggle. Default: false for setup, true when connectorId set */
    showToggle?: boolean;
    /**
     * Show the configuration form. False for a connector that has nothing to configure. Default:
     * true
     */
    showConfiguration?: boolean;
    /** Show danger zone (delete config/data). Default: false */
    showDangerZone?: boolean;
    /** Show capabilities card. Default: false */
    showCapabilities?: boolean;
    /** Default: "save-and-finish" when picking from the grid, "save-only" when a connector is given */
    primaryAction?: "save-and-finish" | "save-only";
    /**
     * Whether to show .env variable name hints in the config form. False for non-platform-admin
     * users.
     */
    showEnvVarHints?: boolean;
    /** See the `historyCardId` of the mylife notice. */
    historyCardId?: string | null;
    /** See the config form's `saveLabel`. */
    saveLabel?: string;
    /** `setup` is the form inside a setup or migration step. See the config form's `variant`. */
    variant?: "settings" | "setup";
    /** Extra UI after config form */
    extras?: Snippet<[{ connector: AvailableConnector; isActive: boolean; isSaving: boolean }]>;
  }

  let {
    connectorId,
    onComplete,
    onCancel,
    showToggle = connectorId !== undefined,
    showConfiguration = true,
    showDangerZone = false,
    showCapabilities = false,
    primaryAction = connectorId ? "save-only" : "save-and-finish",
    showEnvVarHints = true,
    historyCardId,
    saveLabel,
    variant = "settings",
    extras,
  }: Props = $props();

  // --- State machine ---
  type Step = "selection" | "configuring";
  let step = $state<Step>(connectorId != null ? "configuring" : "selection");

  // --- User-selected connector (when picking from the grid) ---
  let manuallySelectedId = $state<string | undefined>(undefined);
  const activeId = $derived(manuallySelectedId ?? connectorId);

  // Asked here rather than read from the layout: the setup wizard signs the owner in without a
  // navigation, so the layout's grant is the anonymous one until the next page load.
  const permissionsQuery = getMyPermissions();
  const canSetUp = $derived(
    canSetUpConnectors(
      permissionsQuery.current?.scopes,
      permissionsQuery.current?.refusedAsDemoSubject
    )
  );
  const canManage = $derived(
    canChangeTenantSettings(
      permissionsQuery.current?.scopes,
      permissionsQuery.current?.refusedAsDemoSubject
    )
  );
  const canChangeTherapy = $derived(
    permissionsQuery.current?.refusedAsDemoSubject !== true &&
      satisfiesScope(permissionsQuery.current?.scopes ?? [], "therapy.readwrite")
  );

  // --- Reactive queries ---
  const servicesOverviewQuery = getServicesOverview();
  const schemaQuery = $derived(activeId ? getConnectorSchema(activeId) : null);
  const configQuery = $derived(activeId && canSetUp ? getConnectorConfiguration(activeId) : null);
  const effectiveConfigQuery = $derived(
    activeId && canSetUp ? getConnectorEffectiveConfig(activeId) : null
  );
  const dataSummaryQuery = $derived(activeId ? getConnectorDataSummary(activeId) : null);
  const capabilitiesQuery = $derived(activeId ? getConnectorCapabilities(activeId) : null);
  retainQuery(() => schemaQuery);
  retainQuery(() => configQuery);
  retainQuery(() => effectiveConfigQuery);
  retainQuery(() => dataSummaryQuery);
  retainQuery(() => capabilitiesQuery);
  const statusQuery = $derived(canSetUp ? getAllConnectorStatus() : null);
  retainQuery(() => statusQuery);

  // --- Derived data from queries ---
  const servicesOverview = $derived(servicesOverviewQuery.current ?? null);

  const connectorInfo = $derived(
    activeId && servicesOverview
      ? (servicesOverview.availableConnectors?.find(
          (c) => c.id?.toLowerCase() === activeId!.toLowerCase()
        ) ?? null)
      : null
  );

  const schema = $derived(
    schemaQuery?.current && activeId
      ? normalizeConnectorJsonSchema(schemaQuery.current, activeId)
      : null
  );

  const existingConfig = $derived(configQuery?.current ?? null);
  /**
   * The API answers 404 when nothing is stored for the connector. A query's error is the error
   * body.
   */
  const configNotStored = $derived(configQuery?.error?.status === 404);
  const configSettled = $derived(
    !!configQuery && !configQuery.loading && (!configQuery.error || configNotStored)
  );
  const configFailed = $derived(!!configQuery?.error && !configNotStored);
  const storedConfiguration = $derived.by((): Record<string, unknown> => {
    const data = existingConfig?.configuration?.rootElement ?? existingConfig?.configuration;
    return data && typeof data === "object" ? { ...data } : {};
  });
  const effectiveConfig = $derived(effectiveConfigQuery?.current ?? null);
  const dataSummary = $derived(dataSummaryQuery?.current ?? null);
  const connectorCapabilities = $derived(capabilitiesQuery?.current ?? null);
  const savedSecretStopsAt = $derived(
    connectorCapabilities?.savedSecretStopsAt
      ? formatMediumDate(accessEndDate(connectorCapabilities.savedSecretStopsAt))
      : null
  );
  /** When the credential that already held a secret this page saved stops, as the save reported it. */
  let secretInUseStopsAt = $state<string | null>(null);

  const connectorStatus = $derived.by(() => {
    const statuses = statusQuery?.current;
    if (!statuses || !activeId) return null;
    return statuses.find((s) => s.connectorName?.toLowerCase() === activeId!.toLowerCase()) ?? null;
  });

  // --- User-editable state ---
  let configuration = $state<Record<string, unknown>>({});
  let secrets = $state<Record<string, string>>({});

  // CareLink uses a browser-based sign-in (manual-paste OAuth) instead of a stored password.
  const isCareLink = $derived(connectorInfo?.id?.toLowerCase() === "carelink");
  const isMyLife = $derived(connectorInfo?.id?.toLowerCase() === "mylife");
  const isTidepool = $derived(connectorInfo?.id?.toLowerCase() === "tidepool");
  const isGlooko = $derived(connectorInfo?.id?.toLowerCase() === "glooko");
  let glookoMode = $state<ReturnType<typeof GlookoModeNotice>>();

  /** Whether the last CareLink sign-in put another username in the form. */
  let careLinkNameReplaced = $state(false);
  /** Whether a CareLink sign-in waits for the save that completes the setup. */
  let careLinkSignedIn = $state(false);
  let configForm = $state<ReturnType<typeof ConnectorConfigForm>>();

  function onCareLinkConnected(info: {
    server: "EU" | "US";
    username?: string | null;
    country?: string | null;
    typed?: boolean;
  }) {
    const entered = String(configuration.username ?? "").trim();
    careLinkNameReplaced =
      !info.typed &&
      !!info.username &&
      !!entered &&
      entered.toLowerCase() !== info.username.toLowerCase();

    const account: Record<string, unknown> = { server: info.server };
    if (info.username) account.username = info.username;
    if (info.country) account.countryCode = info.country.toLowerCase();
    takeCareLinkAccount(account);
  }

  /**
   * Shows an account that the server has stored beside its token. An older value left in the form
   * would be saved over it, and the token would not be used.
   */
  function takeCareLinkAccount(account: Record<string, unknown>) {
    careLinkSignedIn = true;
    if (configForm) configForm.takeStored(account);
    else configuration = { ...configuration, ...account };
  }

  function forgetCareLinkSignIn() {
    careLinkNameReplaced = false;
    careLinkSignedIn = false;
  }

  /** The stored CareLink account the form last took. */
  let takenAccount: string | undefined;

  // The desktop app stores the account it signed in without this page, so a refreshed configuration
  // can name another account than the form does.
  $effect(() => {
    if (!isCareLink || seededConnectorId !== activeId) return;
    const { server, username, countryCode } = storedConfiguration;
    const account = JSON.stringify([server, username, countryCode]);
    if (takenAccount !== undefined && takenAccount !== account && username) {
      untrack(() => {
        const shown = [configuration.server, configuration.username, configuration.countryCode];
        if (JSON.stringify(shown) !== account)
          takeCareLinkAccount({ server, username, countryCode });
      });
    }
    takenAccount = account;
  });

  // --- UI state ---
  let isSaving = $state(false);
  const message = createMessageState({ clearAfterMs: 5000 });

  // --- Loading / error derived from queries ---
  const isLoading = $derived.by(() => {
    if (step === "selection") return servicesOverviewQuery.loading;
    // In configure mode, we need overview + schema at minimum
    if (servicesOverviewQuery.loading || permissionsQuery.loading) return true;
    if (activeId && (schemaQuery?.loading ?? true)) return true;
    return false;
  });

  const error = $derived.by(() => {
    if (servicesOverviewQuery.error) return "Failed to load available connectors";
    if (activeId && !servicesOverviewQuery.loading && connectorInfo === null)
      return `Connector "${activeId}" not found`;
    if (schemaQuery?.error) return "Failed to load connector configuration";
    if (configFailed && seededConnectorId !== activeId)
      return "Failed to load connector configuration";
    return null;
  });

  // --- Derived ---
  const displayName = $derived(connectorInfo?.name || connectorId || "");
  const hasExistingConfig = $derived(!!existingConfig || !!connectorStatus?.hasDatabaseConfig);
  const isActive = $derived(existingConfig?.isActive ?? connectorStatus?.isEnabled ?? false);
  const hasSecrets = $derived(connectorStatus?.hasSecrets ?? false);
  const handedOffAdoptsSecret = $derived(
    isHandedOffSession() && connectorCapabilities?.adoptsSecret === true
  );
  /**
   * A connector that adopts a saved API secret as a credential, which a handed-off session may not
   * make. A capability or status still loading shows a skeleton; a failed one is unknown, so the
   * form stays and the server's refusal is the backstop.
   */
  const needsSignInForSecret = $derived(
    handedOffAdoptsSecret && statusQuery?.current !== undefined && !hasSecrets
  );
  /**
   * Loading with no answer yet: a query that reloads keeps its answer, and a failed one waits for
   * nothing.
   */
  const unanswered = (query: { current?: unknown; loading: boolean } | null) =>
    query?.current === undefined && query?.loading === true;
  const waitingForStatus = $derived(
    isHandedOffSession() &&
      (unanswered(capabilitiesQuery) || (handedOffAdoptsSecret && unanswered(statusQuery)))
  );
  const hasRuntimeConfig = $derived(
    schema && schema.properties && Object.keys(schema.properties).length > 0
  );
  const hasData = $derived(dataSummary && (dataSummary.total ?? 0) > 0);

  /** The connector whose stored config has already been loaded into the form. */
  let seededConnectorId = $state<string | undefined>(undefined);

  // --- Seed the form from the stored config, once per connector ---
  // setActive invalidates GetConfiguration, so this runs again after the enable/disable
  // toggle; re-seeding then would discard edits the user hasn't saved yet.
  $effect(() => {
    const s = schema;
    const id = activeId;
    if (!s || !id || !configSettled || seededConnectorId === id) return;

    if (Object.keys(storedConfiguration).length > 0) {
      configuration = { ...storedConfiguration };
    } else {
      configuration = getDefaultsFromSchema(s);
    }
    secrets = {};
    forgetCareLinkSignIn();
    seededConnectorId = id;
  });

  function getDefaultsFromSchema(s: JsonSchema): Record<string, unknown> {
    const defaults: Record<string, unknown> = {};
    for (const [propName, propSchema] of Object.entries(s.properties)) {
      if (propSchema.default !== undefined) {
        defaults[propName] = propSchema.default;
      }
    }
    return defaults;
  }

  // --- Selection ---
  async function selectConnector(connector: AvailableConnector) {
    manuallySelectedId = connector.id;
    step = "configuring";
    // Reactive queries auto-fetch when activeId changes
  }

  let fieldErrors = $state<Record<string, string[]>>({});

  // --- Approval of private addresses ---
  /** The addresses the dialog asks about, which the server named, and what waits for the answer. */
  let approval = $state<{ origins: string[]; answer: (approved: boolean) => void } | null>(null);

  function askApproval(origins: string[]): Promise<boolean> {
    return new Promise((resolve) => {
      approval = { origins, answer: resolve };
    });
  }

  function answerApproval(approved: boolean) {
    const asked = approval;
    approval = null;
    asked?.answer(approved);
  }

  /** Saves, and asks once when the server wants an address approved. False when the answer is no. */
  async function saveWithApproval(
    connectorName: string,
    request: Record<string, unknown>
  ): Promise<boolean> {
    try {
      await saveConfiguration({ connectorName, request });
    } catch (e) {
      const origins = addressesToApprove(e);
      if (!origins) throw e;
      if (!(await askApproval(origins))) return false;
      await saveConfiguration({ connectorName, request, approvedOrigins: origins });
    }
    return true;
  }

  // --- Configuration save ---
  async function handleSave(
    config: Record<string, unknown>,
    newSecrets: Record<string, string>
  ): Promise<boolean> {
    if (!connectorInfo?.id) {
      fieldErrors = {};
      message.error(
        "Nocturne did not save the connector. It has not loaded this connector yet. Your changes are still in this form."
      );
      return false;
    }

    message.clear();
    fieldErrors = {};

    // A sync stores data without a word to this page, and the form warns whose data that is.
    if (Object.values(schema?.properties ?? {}).some((property) => property["x-listsPeople"])) {
      try {
        await dataSummaryQuery?.refresh();
      } catch {
        // The save does not depend on the summary.
      }
    }

    try {
      const newMode = await glookoMode?.askBeforeSave(
        config,
        isActive || primaryAction === "save-and-finish"
      );
      if (newMode === false || !(await saveWithApproval(connectorInfo.id, config))) {
        message.error("Nocturne did not save the connector. Your changes are still in this form.");
        return false;
      }

      if (Object.keys(newSecrets).length > 0) {
        const saved = await saveSecrets({
          connectorName: connectorInfo.id,
          request: newSecrets,
        });
        secretInUseStopsAt =
          saved?.secretAlreadyInUse && saved.secretInUseStopsAt
            ? formatMediumDate(accessEndDate(saved.secretInUseStopsAt))
            : null;
      }

      // In wizard/setup mode, activate the connector after saving
      if (primaryAction === "save-and-finish") {
        await setConnectorActive({
          connectorName: connectorInfo.id,
          request: { isActive: true },
        });
      }

      // Secrets are write-only — drop the entered values once they're stored.
      secrets = {};
      forgetCareLinkSignIn();

      // The notice says why the mode did not change, so the page stays open for it.
      if (newMode && !(await glookoMode?.confirm(newMode))) return true;
      if (!newMode) glookoMode?.refresh();

      message.success("Configuration saved", { wash: true });

      if (primaryAction === "save-and-finish") onComplete?.();
    } catch (e) {
      confirmIdentity.askAfterRefusal(e);
      fieldErrors = errorFields(e) ?? {};
      message.error(
        describeSubmitError(e, "Failed to save configuration", privateAddressMessages())
      );
      throw e;
    }

    return true;
  }

  // --- Toggle ---
  async function handleToggleActive(active: boolean) {
    if (!connectorInfo?.id) return;

    isSaving = true;
    message.clear();
    try {
      await setConnectorActive({
        connectorName: connectorInfo.id,
        request: { isActive: active },
      });
      message.success(active ? "Connector enabled" : "Connector disabled", { wash: active });
    } catch (e) {
      message.error(describeSubmitError(e, "Failed to update connector state"));
    }

    isSaving = false;
  }

  // --- Utility ---
  function resetToSelection() {
    step = "selection";
    manuallySelectedId = undefined;
    // Reactive queries auto-clean when activeId becomes undefined
    seededConnectorId = undefined;
    configuration = {};
    secrets = {};
    forgetCareLinkSignIn();
    message.clear();
  }
</script>

<ConfirmDialog
  open={approval !== null}
  onOpenChange={(open) => {
    if (!open) answerApproval(false);
  }}
  title="Allow a private address?"
  confirmLabel="Allow and save"
  onConfirm={() => answerApproval(true)}
>
  {#snippet description()}
    This connector uses an address on the private network of the server. Allow it only if you know
    this address.
  {/snippet}
  <ul class="space-y-1" data-testid="private-addresses">
    {#each approval?.origins ?? [] as origin (origin)}
      <li class="break-all font-mono text-sm">{addressHost(origin)}</li>
    {/each}
  </ul>
</ConfirmDialog>

<!-- SELECTION STEP -->
{#if step === "selection"}
  <ConnectorSelectionGrid
    {servicesOverview}
    {isLoading}
    {error}
    onSelect={selectConnector}
    {onCancel}
  />

  <!-- CONFIGURING STEP -->
{:else if step === "configuring"}
  {#if isLoading}
    <SettingsPageSkeleton cardCount={2} />
  {:else if error}
    <Card variant="destructive">
      <CardContent class="flex items-center gap-3 pt-6">
        <AlertCircle class="h-5 w-5 shrink-0 text-destructive" />
        <div>
          <p class="font-medium">Error</p>
          <p class="text-sm text-muted-foreground">{error}</p>
        </div>
      </CardContent>
    </Card>
  {:else if connectorInfo && schema}
    <div class="space-y-6">
      <!-- Header -->
      <div class="flex items-start justify-between gap-4">
        <div class="min-w-0">
          <h2
            class={
              variant === "setup" ? "text-lg font-semibold" : "text-2xl font-bold tracking-tight"
            }
          >
            {displayName}
          </h2>
          {#if connectorInfo.description}
            <p class="text-muted-foreground">{connectorInfo.description}</p>
          {/if}
        </div>
        {#if canSetUp && showConfiguration && variant === "settings"}
          <Badge variant={isActive ? "default" : "secondary"} class="shrink-0">
            {isActive ? "Active" : "Inactive"}
          </Badge>
        {/if}
      </div>

      {#if isMyLife}
        <MyLifeEndingNotice {historyCardId} />
      {:else if isTidepool}
        <TidepoolFingerSticksNotice />
      {:else if isGlooko && canSetUp}
        <GlookoModeNotice
          bind:this={glookoMode}
          connectorId={connectorInfo.id ?? ""}
          {isActive}
          {canManage}
        />
      {/if}

      <MessageBanner message={message.current} />

      {#if connectorCapabilities?.noProfileCame}
        <Alert.Root data-testid="connector-no-profile">
          <Info class="h-4 w-4" />
          <Alert.Title>No profile came from {displayName}</Alert.Title>
          {#if canChangeTherapy}
            <Alert.Description>
              <p>
                Nocturne has no basal rates, carb ratios or targets. You can enter them in
                <a href={resolve("/(authenticated)/settings/profile")} class="underline">
                  Profiles
                </a>.
              </p>
            </Alert.Description>
          {/if}
        </Alert.Root>
      {/if}

      <!-- Enable/Disable Toggle -->
      {#if showToggle && canSetUp}
        <Card data-testid="connector-enable">
          <CardContent class="flex items-center justify-between gap-4 py-4">
            <div class="space-y-0.5 min-w-0">
              <Label size="lg">Enable connector</Label>
              <p class="text-sm text-muted-foreground">
                When enabled, the connector will actively sync data
              </p>
            </div>
            <Switch
              checked={isActive}
              onCheckedChange={(checked: boolean) => handleToggleActive(checked)}
              disabled={isSaving}
            />
          </CardContent>
        </Card>
      {/if}

      <!-- CareLink browser-based sign-in -->
      {#if isCareLink && canSetUp}
        <CareLinkConnectPanel
          onConnected={onCareLinkConnected}
          onReturn={() => void configQuery?.refresh().catch(() => {})}
        />
      {/if}

      <!-- Configuration Form -->
      {#if !canSetUp}
        <ReadOnlyNotice data-testid="connector-read-only">
          Only members who can set up this site's data sources can configure or enable this
          connector.
        </ReadOnlyNotice>
      {:else if showConfiguration && hasRuntimeConfig}
        {#if connectorCapabilities?.savedSecretMakesNoCredential}
          <p
            class="flex items-start gap-2 text-sm text-muted-foreground"
            data-testid="connector-secret-makes-no-credential"
          >
            <Info class="mt-0.5 size-4 shrink-0" aria-hidden="true" />
            <span>
              Saving a Nightscout API secret here does not create an API secret for uploaders.
            </span>
          </p>
        {/if}
        {#if careLinkNameReplaced}
          <p
            class="flex items-start gap-2 text-sm text-muted-foreground"
            data-testid="carelink-name-replaced"
            role="status"
          >
            <Info class="mt-0.5 size-4 shrink-0" aria-hidden="true" />
            <span>CareLink gave this username. It replaces the name that you entered.</span>
          </p>
        {/if}
        {#if secretInUseStopsAt}
          <p
            class="flex items-start gap-2 text-sm text-muted-foreground"
            data-testid="connector-secret-in-use"
          >
            <Clock class="mt-0.5 size-4 shrink-0" aria-hidden="true" />
            <span>This secret is already in use. It stops on {secretInUseStopsAt}.</span>
          </p>
        {:else if savedSecretStopsAt}
          <p
            class="flex items-start gap-2 text-sm text-muted-foreground"
            data-testid="connector-secret-stops"
          >
            <Clock class="mt-0.5 size-4 shrink-0" aria-hidden="true" />
            <span>Your access ends on {savedSecretStopsAt}. This credential stops then.</span>
          </p>
        {/if}
        {#if needsSignInForSecret}
          <SignInGate reason="Sign in again to connect {displayName}." />
        {:else if waitingForStatus}
          <SettingsPageSkeleton cardCount={1} />
        {:else if seededConnectorId === activeId}
          <ConnectorConfigForm
            bind:this={configForm}
            connectorId={activeId}
            {schema}
            bind:configuration
            bind:secrets
            {effectiveConfig}
            {hasSecrets}
            storedSecrets={connectorStatus?.storedSecrets ?? []}
            {showEnvVarHints}
            {saveLabel}
            lockedKeys={existingConfig?.lockedKeys ?? []}
            unreadableAddresses={existingConfig?.unreadableAddresses ?? []}
            {storedConfiguration}
            {fieldErrors}
            {variant}
            hasStoredData={dataSummary ? (dataSummary.total ?? 0) > 0 : undefined}
            onListPeople={(request) => getConnectorPeople({ connectorName: activeId!, request })}
            needsSave={careLinkSignedIn && primaryAction === "save-and-finish"}
            onSave={handleSave}
          />
        {:else}
          <SettingsPageSkeleton cardCount={1} />
        {/if}
      {:else if showConfiguration}
        <EmptyState
          art="plug"
          variant="card"
          title="No runtime configuration available"
          body={
            connectorInfo?.documentationUrl
              ? "This connector does not support runtime configuration. Check the documentation for environment variable configuration."
              : "This connector does not support runtime configuration. Configure via environment variables on the server."
          }
        />
      {/if}

      <!-- Extras snippet -->
      {#if extras && connectorInfo}
        {@render extras({
          connector: connectorInfo,
          isActive,
          isSaving,
        })}
      {/if}

      <!-- Capabilities -->
      {#if showCapabilities && connectorCapabilities}
        <Card>
          <CardHeader>
            <CardTitle>Sync capabilities</CardTitle>
            <CardDescription>What this connector supports for manual sync</CardDescription>
          </CardHeader>
          <CardContent class="space-y-3">
            <div class="flex items-center justify-between gap-4">
              <span class="shrink-0 text-sm text-muted-foreground">Supported data types</span>
              <div class="flex flex-wrap gap-1 justify-end">
                {#if
                  connectorCapabilities.supportedDataTypes &&
                  connectorCapabilities.supportedDataTypes.length > 0
                }
                  {#each connectorCapabilities.supportedDataTypes as dataType (dataType)}
                    <Badge variant="outline">
                      {dataType}
                    </Badge>
                  {/each}
                {:else}
                  <span class="text-xs text-muted-foreground">Unknown</span>
                {/if}
              </div>
            </div>
            <div class="flex items-center justify-between gap-4">
              <span class="text-sm text-muted-foreground">Historical sync</span>
              <Badge
                variant={connectorCapabilities.supportsHistoricalSync ? "default" : "secondary"}
              >
                {connectorCapabilities.supportsHistoricalSync ? "Supported" : "Not supported"}
              </Badge>
            </div>
            {#if connectorCapabilities.supportsHistoricalSync}
              <p class="text-sm text-muted-foreground">
                <HistoryReach reach={connectorCapabilities.historyReach} />
              </p>
            {/if}
            <div class="flex items-center justify-between gap-4">
              <span class="text-sm text-muted-foreground">Manual sync</span>
              <Badge variant={connectorCapabilities.supportsManualSync ? "default" : "secondary"}>
                {connectorCapabilities.supportsManualSync ? "Enabled" : "Disabled"}
              </Badge>
            </div>
          </CardContent>
        </Card>
      {/if}

      <!-- Documentation Link -->
      {#if connectorInfo.documentationUrl && variant === "setup"}
        <a
          href={connectorInfo.documentationUrl}
          target="_blank"
          rel="external noopener noreferrer"
          class="inline-flex items-center gap-2 text-sm text-primary hover:underline"
        >
          <ExternalLink class="h-4 w-4" />
          View documentation for {displayName}
        </a>
      {:else if connectorInfo.documentationUrl}
        <Card>
          <CardContent class="py-4">
            <a
              href={connectorInfo.documentationUrl}
              target="_blank"
              rel="external noopener noreferrer"
              class="flex items-center gap-2 text-sm text-primary hover:underline"
            >
              <ExternalLink class="h-4 w-4" />
              View documentation for {displayName}
            </a>
          </CardContent>
        </Card>
      {/if}

      <!-- Danger Zone -->
      {#if showDangerZone && connectorInfo?.id}
        <ConnectorDangerZone
          connectorId={connectorInfo.id}
          {displayName}
          {hasExistingConfig}
          hasData={hasData ?? false}
          {dataSummary}
          onConfigDeleted={onCancel}
          onDataDeleted={() => glookoMode?.refresh()}
        />
      {/if}

      <!-- Navigation for wizard flow -->
      {#if !connectorId}
        <div class="flex justify-start pt-2">
          <Button variant="ghost" onclick={resetToSelection}>Back to connectors</Button>
        </div>
      {/if}
    </div>
  {/if}
{/if}
