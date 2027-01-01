<script lang="ts">
  import { ConnectorConfigCategory } from "#lib/constants/connector-config-categories.js";
  import { resolve } from "$app/paths";
  import { untrack } from "svelte";
  import { SvelteSet } from "svelte/reactivity";
  import { Label } from "#lib/components/ui/label/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Switch } from "#lib/components/ui/switch/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import {
    Select,
    SelectContent,
    SelectItem,
    SelectTrigger,
  } from "#lib/components/ui/select/index.js";
  import {
    Card,
    CardContent,
    CardDescription,
    CardHeader,
    CardTitle,
  } from "#lib/components/ui/card/index.js";
  import { Separator } from "#lib/components/ui/separator/index.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import * as Collapsible from "#lib/components/ui/collapsible/index.js";
  import Eye from "@lucide/svelte/icons/eye";
  import EyeOff from "@lucide/svelte/icons/eye-off";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import Save from "@lucide/svelte/icons/save";
  import RotateCcw from "@lucide/svelte/icons/rotate-ccw";
  import ChevronDown from "@lucide/svelte/icons/chevron-down";
  import ChevronRight from "@lucide/svelte/icons/chevron-right";
  import Lock from "@lucide/svelte/icons/lock";
  import {
    isAddress,
    type JsonSchema,
    type JsonSchemaProperty,
  } from "#lib/utils/connector-json-schema.js";
  import type { PropertyCategory } from "#lib/config/connectorPropertyMeta.js";
  import {
    getPropertyMeta,
    type PropertyMeta,
  } from "#lib/config/connector-property-labels.svelte.js";
  import { plural } from "#lib/utils/plural.js";
  import ConnectorPeoplePicker from "#lib/components/connectors/ConnectorPeoplePicker.svelte";
  import { isSamePersonSetting, onlyPersonNamedBy } from "#lib/connectors/person-setting.js";
  import type {
    ConnectorConfigurationResponse,
    ConnectorPeopleResult,
    ConnectorPerson,
    VerifyConnectorCredentialsRequest,
  } from "@nocturne/api-client";

  interface Props {
    /** The connector the form is for, so its fields can use the words that only it needs. */
    connectorId?: string;
    schema: JsonSchema;
    /**
     * The form takes the configuration it mounts with as the saved one, so mount it once that has
     * loaded.
     */
    configuration: Record<string, unknown>;
    secrets?: Record<string, string>;
    /** Effective configuration from the running connector (env var values) */
    effectiveConfig?: Record<string, unknown> | null;
    /** Whether secrets are configured (from API) */
    hasSecrets?: boolean;
    /** The names of the secrets that hold a stored value (from API) */
    storedSecrets?: readonly string[];
    /** Whether to show the .env variable name hints. False for non-platform-admin users. */
    showEnvVarHints?: boolean;
    /**
     * Names the save, for a form whose save also starts something. The save is then the form's one
     * large action.
     */
    saveLabel?: string;
    /** The keys the viewer may not change, as the API reports them (`lockedKeys`). */
    lockedKeys?: readonly string[];
    /**
     * The addresses the API cannot read, as it reports them. Each starts blank, and the save leaves
     * it out until the viewer types an address or presses "Clear address".
     */
    unreadableAddresses?: ConnectorConfigurationResponse["unreadableAddresses"];
    /**
     * The stored configuration as the API returns it, each address masked. An address is shown from
     * here, and the save leaves it out until the viewer presses "Change address", so the API keeps
     * the stored one.
     */
    storedConfiguration: Record<string, unknown>;
    /** What the API refused in the last save, as the messages for each field it names. */
    fieldErrors?: Record<string, string[]>;
    /**
     * `setup` shows only what connecting needs (the General and Credentials categories and any
     * required field) as one flat list, for a form that sits inside a setup or migration step.
     */
    variant?: "settings" | "setup";
    /**
     * Whether the connector has stored data, which stays when another person is chosen. Undefined
     * while that is not known.
     */
    hasStoredData?: boolean;
    /** Lists the people the account follows. Without it the form offers no list. */
    onListPeople?: (request: VerifyConnectorCredentialsRequest) => Promise<ConnectorPeopleResult>;
    /** Shows the save also with no change, for a setup that only the save completes. */
    needsSave?: boolean;
    /** Resolves true when the configuration was saved. False keeps what was typed. */
    onSave: (config: Record<string, unknown>, secrets: Record<string, string>) => Promise<boolean>;
  }

  let {
    connectorId,
    schema,
    configuration = $bindable(),
    secrets = $bindable({}),
    effectiveConfig = null,
    hasSecrets = false,
    storedSecrets = [],
    showEnvVarHints = true,
    saveLabel,
    lockedKeys = [],
    unreadableAddresses = [],
    storedConfiguration,
    fieldErrors = {},
    variant = "settings",
    hasStoredData,
    onListPeople,
    needsSave = false,
    onSave,
  }: Props = $props();

  const setup = $derived(variant === "setup");
  const envHints = $derived(showEnvVarHints && !setup);
  const SETUP_CATEGORIES: ReadonlySet<PropertyCategory> = new Set(["General", "Credentials"]);

  function shownInVariant(propName: string): boolean {
    return (
      !setup ||
      SETUP_CATEGORIES.has(getPropertyMeta(propName).category) ||
      (schema.required ?? []).includes(propName)
    );
  }

  // Track which secret fields are visible
  const visibleSecrets = new SvelteSet<string>();

  const changingAddresses = new SvelteSet<string>();

  function shownAddress(propName: string): string {
    const shown = storedConfiguration[propName];
    return typeof shown === "string" ? shown : "";
  }

  function isUnreadable(propName: string): boolean {
    return unreadableAddresses.includes(propName);
  }

  /** With no stored address there is nothing to keep, so the field is an input from the start. */
  function isChangingAddress(propName: string): boolean {
    return (
      changingAddresses.has(propName) ||
      (shownAddress(propName) === "" && !lockedKeys.includes(propName) && !isUnreadable(propName))
    );
  }

  function isAddressInput(propName: string): boolean {
    return (
      isChangingAddress(propName) || (isUnreadable(propName) && !lockedKeys.includes(propName))
    );
  }

  /** An unreadable address emptied again is left out of the save: only "Clear address" clears it. */
  function typeAddress(propName: string, value: string) {
    if (isUnreadable(propName) && value.trim() === "") {
      changingAddresses.delete(propName);
    } else {
      changingAddresses.add(propName);
    }
    setPropertyValue(propName, value);
  }

  function changeAddress(propName: string) {
    changingAddresses.add(propName);
    setPropertyValue(propName, "");
  }

  function keepAddress(propName: string) {
    changingAddresses.delete(propName);
    setPropertyValue(propName, initialConfiguration[propName]);
  }

  function sentConfiguration(): Record<string, unknown> {
    return Object.fromEntries(
      Object.entries(configuration).filter(
        ([key]) => !isAddress(schema.properties[key]) || isChangingAddress(key)
      )
    );
  }

  let initialConfiguration = $state<Record<string, unknown>>(untrack(() => ({ ...configuration })));

  /**
   * The configuration whose person the stored data belongs to. A save does not replace it while
   * there is data, which is still that of the person before.
   */
  let dataConfiguration = $state.raw<Record<string, unknown>>(
    untrack(() => ({ ...configuration }))
  );
  $effect(() => {
    if (hasStoredData === false) dataConfiguration = initialConfiguration;
  });

  function dataPerson(propName: string): string {
    return String(dataConfiguration[propName] ?? effectiveConfig?.[propName] ?? "").trim();
  }

  /** The people last listed, by whom two values of the field can be told to name one person. */
  let listedPeople = $state.raw<ConnectorPerson[]>([]);

  /**
   * Whose the stored data is, as far as the list tells: "unknown" when it does not have both
   * people.
   */
  function storedDataPerson(propName: string): "same" | "other" | "unknown" {
    const before = dataPerson(propName);
    const now = String(getPropertyValue(propName) ?? "");
    if (isSamePersonSetting(before, now)) return "same";

    const owner = onlyPersonNamedBy(listedPeople, before);
    const chosen = onlyPersonNamedBy(listedPeople, now);
    if (!owner || !chosen) return "unknown";
    return owner.id === chosen.id ? "same" : "other";
  }

  /** What the form signs in with now: each typed secret, and the stored one of each left blank. */
  function signInRequest(): VerifyConnectorCredentialsRequest {
    const names = schema.secrets ?? [];
    const typed = names.filter((name) => getSecretValue(name).trim());
    return {
      configuration: Object.fromEntries(
        Object.entries(sentConfiguration()).filter(([key]) => schema.properties[key]?.["x-signsIn"])
      ),
      secrets: Object.fromEntries(typed.map((name) => [name, getSecretValue(name)])),
      storedSecrets: names.filter(
        (name) =>
          !typed.includes(name) &&
          storedSecrets.some((stored) => stored.toLowerCase() === name.toLowerCase())
      ),
    };
  }

  /** The API refuses a form without a required setting, in words that are not for this list. */
  async function listPeople(
    list: NonNullable<Props["onListPeople"]>,
    request: VerifyConnectorCredentialsRequest
  ): Promise<ConnectorPeopleResult> {
    const blank = (schema.required ?? []).some(
      (name) =>
        schema.properties[name]?.["x-signsIn"] &&
        !(schema.secrets ?? []).includes(name) &&
        !String(getPropertyValue(name) ?? "").trim()
    );
    if (blank) return { supported: true, signInNeeded: true };

    const result = await list(request);
    if (result.people) listedPeople = result.people;
    return result;
  }

  let isSaving = $state(false);

  const hasAnyUnsavedChanges = $derived.by(() => {
    for (const key of changingAddresses) {
      if (isUnreadable(key)) return true;
    }
    const allKeys = new Set([...Object.keys(configuration), ...Object.keys(initialConfiguration)]);
    for (const key of allKeys) {
      if (String(configuration[key] ?? "") !== String(initialConfiguration[key] ?? "")) {
        return true;
      }
    }
    for (const value of Object.values(secrets)) {
      if (value && value.trim()) return true;
    }
    return false;
  });

  // Track if advanced section is expanded
  let advancedExpanded = $state(false);

  // Category priority order
  const CATEGORY_ORDER: Record<string, number> = {
    General: 0,
    Connection: 1,
    Credentials: 2, // Rendered in credentials card, not here
    Sync: 3,
    Advanced: 100, // Always last
    Other: 99,
  };

  // Group properties by category
  const groupedProperties = $derived.by(() => {
    const groups: Record<
      string,
      {
        name: string;
        order: number;
        properties: [string, JsonSchemaProperty][];
      }
    > = {};
    const secretFieldSet = new Set(schema.secrets ?? []);

    // Initialize category groups
    for (const propName of Object.keys(schema.properties)) {
      const propSchema = schema.properties[propName];

      // Skip secret fields - they're handled separately
      if (secretFieldSet.has(propName)) continue;

      // Skip hidden fields - connector derives these automatically
      if (propSchema["x-hidden"] === true) continue;

      // Skip 'enabled' field - it's controlled by the "Enable Connector" toggle
      if (propName.toLowerCase() === "enabled") continue;

      if (!shownInVariant(propName)) continue;

      const category = getPropertyMeta(propName).category;

      // Skip credential-category fields - they're shown in the credentials card
      if (category === ConnectorConfigCategory.Credentials) continue;

      if (!groups[category]) {
        groups[category] = {
          name: category,
          order: CATEGORY_ORDER[category] ?? 50,
          properties: [],
        };
      }

      groups[category].properties.push([propName, propSchema]);
    }

    // Filter empty groups and sort
    return Object.values(groups)
      .filter((g) => g.properties.length > 0)
      .sort((a, b) => a.order - b.order);
  });

  // Separate main and advanced groups
  const mainGroups = $derived(
    groupedProperties.filter((g) => g.name !== ConnectorConfigCategory.Advanced)
  );
  const advancedGroup = $derived(
    groupedProperties.find((g) => g.name === ConnectorConfigCategory.Advanced)
  );

  // Get secret fields
  const secretFields = $derived.by(() => {
    const secretNames = schema.secrets ?? [];
    return secretNames
      .map((name) => ({
        name,
        schema: schema.properties[name],
      }))
      .filter((s) => s.schema && s.schema["x-hidden"] !== true && shownInVariant(s.name));
  });

  // Get non-secret fields in the Credentials category
  const credentialFields = $derived.by(() => {
    const secretFieldSet = new Set(schema.secrets ?? []);
    return Object.entries(schema.properties)
      .filter(
        ([name, propSchema]) =>
          getPropertyMeta(name).category === ConnectorConfigCategory.Credentials &&
          !secretFieldSet.has(name) &&
          propSchema["x-hidden"] !== true &&
          shownInVariant(name)
      )
      .map(([name, schema]) => ({ name, schema }));
  });

  function getPropertyValue(propName: string): unknown {
    // Priority: user configuration > effective config from connector > schema default
    if (propName in configuration && configuration[propName] !== undefined) {
      return configuration[propName];
    }
    if (effectiveConfig && propName in effectiveConfig) {
      return effectiveConfig[propName];
    }
    return schema.properties[propName]?.default;
  }

  function getEnvVarValue(propName: string): unknown {
    // Get the value from the running connector (env var source)
    if (effectiveConfig && propName in effectiveConfig) {
      return effectiveConfig[propName];
    }
    return undefined;
  }

  function hasUnsavedChanges(propName: string): boolean {
    // Check if the current value differs from the initial loaded value
    if (isUnreadable(propName) && changingAddresses.has(propName)) return true;
    const currentValue = configuration[propName];
    const initialValue = initialConfiguration[propName];

    if (currentValue === undefined && initialValue === undefined) return false;
    return String(currentValue ?? "") !== String(initialValue ?? "");
  }

  function hasEnvOverride(propName: string): boolean {
    // Check if there's an env var value that differs from the schema default
    const envValue = getEnvVarValue(propName);
    if (envValue === undefined) return false;

    const defaultValue = schema.properties[propName]?.default;
    return String(envValue) !== String(defaultValue ?? "");
  }

  function hasUserOverride(propName: string): boolean {
    // Check if user has set a value different from the env var
    if (!(propName in configuration) || configuration[propName] === undefined) {
      return false;
    }
    const envValue = getEnvVarValue(propName);
    if (envValue === undefined) {
      return false;
    }
    // Compare values (handle type coercion for booleans/numbers)
    return String(configuration[propName]) !== String(envValue);
  }

  function resetToEnvVar(propName: string) {
    const envValue = getEnvVarValue(propName);
    if (envValue !== undefined) {
      configuration = { ...configuration, [propName]: envValue };
    } else {
      // Remove user override
      const { [propName]: _, ...rest } = configuration;
      configuration = rest;
    }
  }

  function setPropertyValue(propName: string, value: unknown) {
    configuration = { ...configuration, [propName]: value };
  }

  function optionLabel(meta: PropertyMeta, option: unknown): string {
    return meta.optionLabels?.[String(option)] ?? String(option);
  }

  /** A select holds strings, so a numeric choice is read back as the number the schema lists. */
  function optionValue(propSchema: JsonSchemaProperty, selected: string): string | number {
    return propSchema.enum?.find((option) => String(option) === selected) ?? selected;
  }

  /** Whether a property that is on needs a secret that is neither stored nor typed. */
  function lacksNeededSecret(propName: string, propSchema: JsonSchemaProperty): boolean {
    const needed = propSchema["x-needsSecret"];
    return (
      needed !== undefined &&
      needed in schema.properties &&
      Boolean(getPropertyValue(propName)) &&
      !getSecretValue(needed) &&
      !storedSecrets.some((stored) => stored.toLowerCase() === needed.toLowerCase())
    );
  }

  function getSecretValue(propName: string): string {
    return secrets[propName] ?? "";
  }

  function setSecretValue(propName: string, value: string) {
    secrets = { ...secrets, [propName]: value };
  }

  function toggleSecretVisibility(propName: string) {
    if (visibleSecrets.has(propName)) {
      visibleSecrets.delete(propName);
    } else {
      visibleSecrets.add(propName);
    }
  }

  async function handleSave() {
    isSaving = true;
    try {
      const nonEmptySecrets: Record<string, string> = {};
      for (const [key, value] of Object.entries(secrets)) {
        if (value && value.trim()) nonEmptySecrets[key] = value;
      }
      if (await onSave(sentConfiguration(), nonEmptySecrets)) {
        initialConfiguration = { ...configuration };
        secrets = {};
        changingAddresses.clear();
      }
    } catch {
      // The parent has shown the failure; the form stays dirty for a retry.
    } finally {
      isSaving = false;
    }
  }

  /**
   * Shows values that the server has stored itself, also over typed ones, and takes them as saved:
   * Cancel does not go back past them.
   */
  export function takeStored(values: Record<string, unknown>) {
    configuration = { ...configuration, ...values };
    initialConfiguration = { ...initialConfiguration, ...values };
  }

  function handleCancel() {
    configuration = { ...initialConfiguration };
    secrets = {};
    visibleSecrets.clear();
    changingAddresses.clear();
  }
</script>

{#snippet envVarHint(envVar: string | undefined)}
  {#if envVar && envHints}
    <p class="text-xs text-muted-foreground/70">
      <code class="bg-muted px-1 rounded break-all">{envVar}</code>
    </p>
  {/if}
{/snippet}

{#snippet fieldMessages(propName: string)}
  {#each fieldErrors[propName] ?? [] as message (message)}
    <p class="text-sm text-destructive" role="alert" data-testid="field-error-{propName}">
      {message}
    </p>
  {/each}
{/snippet}

{#snippet changeStatus(propName: string)}
  {#if !setup}
    {#if hasUnsavedChanges(propName)}
      <Badge variant="default">Unsaved</Badge>
    {:else if hasUserOverride(propName) && !lockedKeys.includes(propName)}
      <Badge variant="secondary">Modified</Badge>
      <Button
        variant="ghost"
        size="icon-xs"
        title="Reset to environment variable value"
        onclick={() => resetToEnvVar(propName)}
      >
        <RotateCcw class="h-3 w-3" />
      </Button>
    {:else if hasEnvOverride(propName)}
      <Badge variant="outline">From env</Badge>
    {/if}
  {/if}
{/snippet}

{#snippet secretField(name: string)}
  {@const secretMeta = getPropertyMeta(name, connectorId)}
  {@const propSchema = schema.properties[name]}
  <div class="space-y-2" data-connector-field={name}>
    <Label>
      {secretMeta.label}
      {#if !(schema.required ?? []).includes(name)}
        <span class="font-normal text-muted-foreground">(optional)</span>
      {/if}
    </Label>
    <div class="flex gap-2">
      <Input
        type={visibleSecrets.has(name) ? "text" : "password"}
        value={getSecretValue(name)}
        placeholder={
          setup && !hasSecrets ? undefined : "Enter to update (leave blank to keep current)"
        }
        oninput={(e: Event & { currentTarget: HTMLInputElement }) =>
          setSecretValue(name, e.currentTarget.value)
        }
        class="flex-1"
      />
      <Button
        variant="outline"
        size="icon"
        aria-label={visibleSecrets.has(name) ? "Hide secret" : "Show secret"}
        onclick={() => toggleSecretVisibility(name)}
      >
        {#if visibleSecrets.has(name)}
          <EyeOff class="h-4 w-4" />
        {:else}
          <Eye class="h-4 w-4" />
        {/if}
      </Button>
    </div>
    {#if secretMeta.description}
      <p class="text-sm text-muted-foreground">
        {secretMeta.description}
      </p>
    {/if}
    {#if propSchema["x-envVar"] && envHints}
      <p class="text-xs text-muted-foreground/70">
        Environment variable:
        <code class="bg-muted px-1 rounded break-all">
          {propSchema["x-envVar"]}
        </code>
      </p>
    {/if}
    {@render fieldMessages(name)}
  </div>
{/snippet}

{#snippet addressField(propName: string, propSchema: JsonSchemaProperty)}
  {@const meta = getPropertyMeta(propName, connectorId)}
  {@const shown = shownAddress(propName)}
  {@const locked = lockedKeys.includes(propName)}
  {@const unread = isUnreadable(propName) && !changingAddresses.has(propName) && !locked}
  <div class="flex flex-wrap items-center gap-2">
    <Label for={isAddressInput(propName) ? `address-${propName}` : undefined}>
      {meta.label}
    </Label>
    {#if !setup && hasUnsavedChanges(propName)}
      <Badge variant="default">Unsaved</Badge>
    {/if}
  </div>
  {#if isAddressInput(propName)}
    <div class="flex flex-wrap items-center gap-2">
      <Input
        id="address-{propName}"
        type="url"
        value={String(configuration[propName] ?? "")}
        placeholder="https://..."
        class="min-w-0 flex-1"
        aria-describedby={unread ? `${propName}-unreadable` : undefined}
        oninput={(e: Event & { currentTarget: HTMLInputElement }) =>
          typeAddress(propName, e.currentTarget.value)
        }
      />
      {#if shown}
        <Button variant="ghost" size="sm" onclick={() => keepAddress(propName)}>
          Keep current address
        </Button>
      {:else if unread && !(schema.required ?? []).includes(propName)}
        <Button variant="ghost" size="sm" onclick={() => changeAddress(propName)}>
          Clear address
        </Button>
      {/if}
    </div>
  {:else}
    <div class="flex flex-wrap items-center justify-between gap-2">
      <span class="min-w-0 break-all text-sm" data-testid="address-{propName}">
        {#if shown}
          {shown}
        {:else if isUnreadable(propName)}
          Nocturne cannot read the stored address.
        {:else}
          No address
        {/if}
      </span>
      {#if !locked}
        <Button variant="outline" size="sm" onclick={() => changeAddress(propName)}>
          Change address
        </Button>
      {/if}
    </div>
  {/if}
  {#if unread}
    <p
      id="{propName}-unreadable"
      class="text-sm text-destructive"
      data-testid="unreadable-{propName}"
    >
      Nocturne cannot read the stored address. Enter it again or clear it.
    </p>
  {/if}
  {#if locked}
    <p id="{propName}-locked" class="text-sm text-muted-foreground" data-testid="locked-{propName}">
      Only members who can manage this site's settings can change this address while a secret is
      saved or data is sent to it.
    </p>
  {/if}
  {#if meta.description}
    <p class="text-sm text-muted-foreground">{meta.description}</p>
  {/if}
  {@render envVarHint(propSchema["x-envVar"])}
{/snippet}

{#snippet personChoice(propName: string)}
  {@const person = storedDataPerson(propName)}
  {#if onListPeople}
    <ConnectorPeoplePicker
      value={String(getPropertyValue(propName) ?? "")}
      signIn={signInRequest()}
      onList={(request) => listPeople(onListPeople, request)}
      onChoose={(id) => setPropertyValue(propName, id)}
    />
  {/if}
  <div role="status" class="text-sm text-warning">
    {#if hasStoredData && person !== "same"}
      <div class="space-y-1" data-testid="other-person-{propName}">
        <p>
          {#if person === "other"}
            The data that this connector stored belongs to the person chosen before. Nocturne does
            not delete it.
          {:else}
            The data that this connector stored can belong to a different person. Nocturne does not
            delete it.
          {/if}
        </p>
        {#if connectorId && !setup}
          {#if hasUnsavedChanges(propName)}
            <p>Save this change before you delete that data.</p>
          {/if}
          <p>
            To remove that data, go to
            <a
              class="underline"
              href={resolve(`settings/connectors/${connectorId}#connector-danger-zone`)}
            >
              Delete synced data
            </a>.
          </p>
        {/if}
      </div>
    {/if}
  </div>
{/snippet}

{#snippet propertyField(propName: string, propSchema: JsonSchemaProperty)}
  {@const meta = getPropertyMeta(propName, connectorId)}
  <div class="space-y-2" data-connector-field={propName}>
    {#if isAddress(propSchema)}
      {@render addressField(propName, propSchema)}
    {:else if propSchema.type === "boolean"}
      <!-- Boolean: Switch -->
      <div class="flex items-center justify-between gap-4">
        <div class="space-y-0.5 min-w-0">
          <div class="flex flex-wrap items-center gap-2">
            <Label>{meta.label}</Label>
            {@render changeStatus(propName)}
          </div>
          {#if meta.description}
            <p class="text-sm text-muted-foreground">
              {meta.description}
            </p>
          {/if}
          {@render envVarHint(propSchema["x-envVar"])}
          {#if lacksNeededSecret(propName, propSchema)}
            <p class="text-sm text-warning" data-testid="needs-secret-{propName}">
              Write-back needs an API secret. Enter one in the
              {getPropertyMeta(propSchema["x-needsSecret"] ?? "", connectorId).label} field.
            </p>
          {/if}
          {#if propSchema["x-sendsRecords"] && getPropertyValue(propName)}
            <p class="text-sm text-warning" data-testid="sent-twice-{propName}">
              WARNING: Do not let an app send its data to both Nocturne and Nightscout while
              write-back is on. Nightscout can count the same insulin and carbs two times. Set each
              app to send to one site only.
            </p>
          {/if}
        </div>
        <Switch
          class="shrink-0"
          checked={Boolean(getPropertyValue(propName))}
          disabled={lockedKeys.includes(propName)}
          aria-describedby={lockedKeys.includes(propName) ? `${propName}-locked` : undefined}
          onCheckedChange={(checked: boolean) => setPropertyValue(propName, checked)}
        />
      </div>
      {#if lockedKeys.includes(propName)}
        <p
          id="{propName}-locked"
          class="text-sm text-muted-foreground"
          data-testid="locked-{propName}"
        >
          Only members who can manage this site's settings can turn this on.
        </p>
      {/if}
    {:else if propSchema.enum}
      <!-- Enum: Select -->
      <div class="flex flex-wrap items-center gap-2">
        <Label>{meta.label}</Label>
        {@render changeStatus(propName)}
      </div>
      {@const chosen = getPropertyValue(propName)}
      {@const choiceDescription = meta.choiceDescription ?? meta.description}
      <Select
        type="single"
        value={String(chosen ?? propSchema.default ?? "")}
        onValueChange={(value) => setPropertyValue(propName, optionValue(propSchema, value))}
      >
        <SelectTrigger>
          <span>
            {chosen === undefined || chosen === null ? "Select..." : optionLabel(meta, chosen)}
          </span>
        </SelectTrigger>
        <SelectContent>
          {#each propSchema.enum as option (option)}
            <SelectItem value={String(option)}>{optionLabel(meta, option)}</SelectItem>
          {/each}
        </SelectContent>
      </Select>
      {#if choiceDescription}
        <p class="text-sm text-muted-foreground">{choiceDescription}</p>
      {/if}
      {@render envVarHint(propSchema["x-envVar"])}
    {:else if propSchema.type === "integer" || propSchema.type === "number"}
      <!-- Number: Input with constraints -->
      <div class="flex flex-wrap items-center gap-2">
        <Label>{meta.label}</Label>
        {@render changeStatus(propName)}
      </div>
      <Input
        type="number"
        value={String(getPropertyValue(propName) ?? "")}
        min={propSchema.minimum}
        max={propSchema.maximum}
        oninput={(e: Event & { currentTarget: HTMLInputElement }) => {
          const target = e.currentTarget;
          const value =
            propSchema.type === "integer" ? parseInt(target.value) : parseFloat(target.value);
          if (!isNaN(value)) {
            setPropertyValue(propName, value);
          }
        }}
      />
      {#if meta.description}
        <p class="text-sm text-muted-foreground">{meta.description}</p>
      {/if}
      {#if propSchema.minimum !== undefined || propSchema.maximum !== undefined}
        <p class="text-xs text-muted-foreground">
          {#if propSchema.minimum !== undefined && propSchema.maximum !== undefined}
            Value must be between {propSchema.minimum} and {propSchema.maximum}
          {:else if propSchema.minimum !== undefined}
            Minimum: {propSchema.minimum}
          {:else if propSchema.maximum !== undefined}
            Maximum: {propSchema.maximum}
          {/if}
        </p>
      {/if}
      {@render envVarHint(propSchema["x-envVar"])}
    {:else}
      <!-- String: Input -->
      <div class="flex flex-wrap items-center gap-2">
        <Label>{meta.label}</Label>
        {@render changeStatus(propName)}
      </div>
      <Input
        type="text"
        value={String(getPropertyValue(propName) ?? "")}
        minlength={propSchema.minLength}
        maxlength={propSchema.maxLength}
        pattern={propSchema.pattern}
        oninput={(e: Event & { currentTarget: HTMLInputElement }) =>
          setPropertyValue(propName, e.currentTarget.value)
        }
      />
      {#if meta.description}
        <p class="text-sm text-muted-foreground">{meta.description}</p>
      {/if}
      {@render envVarHint(propSchema["x-envVar"])}
      {#if propSchema["x-listsPeople"]}
        {@render personChoice(propName)}
      {/if}
    {/if}
    {@render fieldMessages(propName)}
  </div>
{/snippet}

{#if setup}
  <div class="space-y-5">
    {#each groupedProperties as group (group.name)}
      {#each group.properties as [propName, propSchema] (propName)}
        {@render propertyField(propName, propSchema)}
      {/each}
    {/each}
    {#each credentialFields as { name, schema: propSchema } (name)}
      {@render propertyField(name, propSchema)}
    {/each}
    {#each secretFields as { name } (name)}
      {@render secretField(name)}
    {/each}
    {#if secretFields.length > 0}
      <p class="flex items-start gap-2 text-sm text-muted-foreground">
        <Lock class="mt-0.5 size-4 shrink-0" aria-hidden="true" />
        Nocturne keeps secrets encrypted and does not show them again.
      </p>
    {/if}
    <Button size="xl" class="w-full" onclick={handleSave} disabled={isSaving}>
      {#if isSaving}
        <Loader2 class="animate-spin" />
      {/if}
      {saveLabel ?? "Connect"}
    </Button>
  </div>
{:else}
  <div class="space-y-6">
    <!-- Main Configuration Fields by Category -->
    {#each mainGroups as group (group.name)}
      <Card>
        <CardHeader>
          <CardTitle>{group.name}</CardTitle>
        </CardHeader>
        <CardContent class="space-y-4">
          {#each group.properties as [propName, propSchema], i (propName)}
            {@render propertyField(propName, propSchema)}
            {#if i < group.properties.length - 1}
              <Separator />
            {/if}
          {/each}
        </CardContent>
      </Card>
    {/each}

    <!-- Advanced Settings (Collapsible) -->
    {#if advancedGroup && advancedGroup.properties.length > 0}
      <Collapsible.Root bind:open={advancedExpanded}>
        <Card>
          <Collapsible.Trigger class="w-full">
            <CardHeader interactive>
              <div class="flex items-center justify-between">
                <CardTitle class="flex items-center gap-2">
                  {advancedGroup.name}
                  <Badge variant="secondary">
                    {plural(advancedGroup.properties.length, ["# setting", "# settings"])}
                  </Badge>
                </CardTitle>
                {#if advancedExpanded}
                  <ChevronDown class="h-4 w-4 text-muted-foreground" />
                {:else}
                  <ChevronRight class="h-4 w-4 text-muted-foreground" />
                {/if}
              </div>
            </CardHeader>
          </Collapsible.Trigger>
          <Collapsible.Content>
            <CardContent class="space-y-4 pt-0">
              {#each advancedGroup.properties as [propName, propSchema], i (propName)}
                {@render propertyField(propName, propSchema)}
                {#if i < advancedGroup.properties.length - 1}
                  <Separator />
                {/if}
              {/each}
            </CardContent>
          </Collapsible.Content>
        </Card>
      </Collapsible.Root>
    {/if}

    <!-- Credentials Section -->
    {#if secretFields.length > 0 || credentialFields.length > 0}
      <Separator class="my-6" />

      <Card data-testid="connector-credentials">
        <CardHeader>
          <CardTitle class="flex items-center gap-2">
            <Lock class="h-4 w-4" />
            Credentials
          </CardTitle>
          <CardDescription>
            Sensitive credentials are stored encrypted and never displayed after saving.
            {#if hasSecrets}
              <Badge variant="outline" class="ml-2">Configured</Badge>
            {:else}
              <Badge variant="destructive" class="ml-2">Not configured</Badge>
            {/if}
          </CardDescription>
        </CardHeader>
        <CardContent class="space-y-4">
          {#each credentialFields as { name, schema: propSchema }, i (name)}
            {@render propertyField(name, propSchema)}
            {#if i < credentialFields.length - 1 || secretFields.length > 0}
              <Separator />
            {/if}
          {/each}
          {#each secretFields as { name }, i (name)}
            {@render secretField(name)}
            {#if i < secretFields.length - 1}
              <Separator />
            {/if}
          {/each}
        </CardContent>
      </Card>
    {/if}

    <!-- Sticky Save Bar -->
    {#if (hasAnyUnsavedChanges || needsSave) && saveLabel}
      <div
        class="sticky bottom-0 -mx-3 @md:-mx-6 border-t bg-background px-3 @md:px-6 py-4 flex flex-col gap-2"
      >
        <Button size="xl" class="w-full" onclick={handleSave} disabled={isSaving}>
          {#if isSaving}
            <Loader2 class="animate-spin" />
          {/if}
          {saveLabel}
        </Button>
        {#if hasAnyUnsavedChanges}
          <Button variant="ghost" onclick={handleCancel} disabled={isSaving}>Cancel</Button>
        {/if}
      </div>
    {:else if hasAnyUnsavedChanges || needsSave}
      <div
        class="sticky bottom-0 -mx-3 @md:-mx-6 border-t bg-background px-3 @md:px-6 py-4 flex items-center justify-between gap-4"
      >
        <p class="text-sm text-muted-foreground">
          {#if hasAnyUnsavedChanges}You have unsaved changes{/if}
        </p>
        <div class="flex gap-2">
          {#if hasAnyUnsavedChanges}
            <Button variant="outline" onclick={handleCancel} disabled={isSaving}>Cancel</Button>
          {/if}
          <Button onclick={handleSave} disabled={isSaving}>
            {#if isSaving}
              <Loader2 class="mr-2 h-4 w-4 animate-spin" />
              Saving...
            {:else}
              <Save class="mr-2 h-4 w-4" />
              Save
            {/if}
          </Button>
        </div>
      </div>
    {/if}
  </div>
{/if}
