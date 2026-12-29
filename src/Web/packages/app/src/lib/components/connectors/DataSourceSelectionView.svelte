<script lang="ts">
  import { UploaderPlatform, UploaderCategory } from "@nocturne/api-client";
  import type { UploaderApp, DataSourceInfo, AvailableConnector } from "@nocturne/api-client";
  import { getUploaderDescription } from "#lib/utils/uploader-labels.svelte.js";
  import * as Card from "#lib/components/ui/card/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import { Item } from "#lib/components/ui/item/index.js";
  import AlertCircle from "@lucide/svelte/icons/circle-alert";
  import ChevronRight from "@lucide/svelte/icons/chevron-right";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import Smartphone from "@lucide/svelte/icons/smartphone";
  import Cloud from "@lucide/svelte/icons/cloud";
  import Apple from "@lucide/svelte/icons/apple";
  import { EmptyState } from "#lib/components/shared/index.js";
  import AppLogo from "#lib/components/ui/AppLogo.svelte";
  import { connectedSources } from "#lib/setup-plan/plan-marks.js";
  import { SET_UP_ELSEWHERE } from "./set-up-elsewhere.js";
  import SignInGate from "#lib/components/auth/SignInGate.svelte";

  interface Props {
    connectors: AvailableConnector[];
    uploaderApps: UploaderApp[];
    dataSources: DataSourceInfo[];
    isLoading: boolean;
    loadError: string | null;
    onSelectConnector: (id: string) => void;
    onSelectUploader: (app: UploaderApp) => void;
    onSkip: () => void;
    /**
     * True on a handed-off session: connecting an app creates a credential, which the server
     * refuses it.
     */
    signInRequiredForApps?: boolean;
    /** The ids of the connectors and apps in the person's plan. They come first and have a mark. */
    planned?: ReadonlySet<string>;
  }

  const {
    connectors = [],
    uploaderApps = [],
    dataSources = [],
    isLoading = false,
    loadError = null,
    onSelectConnector,
    onSelectUploader,
    onSkip,
    signInRequiredForApps = false,
    planned = new Set(),
  }: Props = $props();

  const isPlanned = (id: string | undefined) => planned.has(id ?? "");
  const connected = $derived(connectedSources(connectors, dataSources));

  function plannedFirst<T extends { id?: string }>(items: T[]): T[] {
    return [
      ...items.filter((item) => isPlanned(item.id)),
      ...items.filter((item) => !isPlanned(item.id)),
    ];
  }

  const offeredConnectors = $derived(
    plannedFirst(connectors.filter((connector) => !SET_UP_ELSEWHERE.has(connector.id ?? "")))
  );

  type PlatformFilter = "all" | UploaderPlatform;
  let platformFilter = $state<PlatformFilter>("all");

  const categoryLabels: Record<string, string> = {
    [UploaderCategory.Cgm]: "CGM apps",
    [UploaderCategory.AidSystem]: "AID systems",
    [UploaderCategory.Uploader]: "General uploaders",
  };

  const categoryOrder = [
    UploaderCategory.Cgm,
    UploaderCategory.AidSystem,
    UploaderCategory.Uploader,
  ];

  const filteredApps = $derived(
    platformFilter === "all"
      ? uploaderApps
      : uploaderApps.filter(
          (app) => app.platform === platformFilter || app.platform === UploaderPlatform.Mobile
        )
  );

  const groupedApps = $derived.by(() => {
    const groups: Record<string, UploaderApp[]> = {};
    for (const app of filteredApps) {
      const cat: string = app.category ?? UploaderCategory.Uploader;
      if (!groups[cat]) groups[cat] = [];
      groups[cat].push(app);
    }
    return categoryOrder
      .filter((cat) => groups[cat]?.length)
      .map((cat) => ({
        category: cat,
        label: categoryLabels[cat] ?? cat,
        apps: plannedFirst(groups[cat]!),
      }));
  });

  function isDetected(appId: string | undefined): boolean {
    if (!appId) return false;
    // Else a planned app looks done as soon as a connector copies readings that it once made.
    if (isPlanned(appId)) return connected.has(appId.toLowerCase());
    return dataSources.some((ds) => ds.sourceType?.toLowerCase() === appId.toLowerCase());
  }

  function getPlatformLabel(platform: UploaderPlatform | undefined): string {
    switch (platform) {
      case UploaderPlatform.IOS:
        return "iOS";
      case UploaderPlatform.Android:
        return "Android";
      case UploaderPlatform.Desktop:
        return "Desktop";
      case UploaderPlatform.Web:
        return "Web";
      case UploaderPlatform.Mobile:
        return "Android and iOS";
      default:
        return "Unknown";
    }
  }
</script>

{#if isLoading}
  <div class="flex items-center justify-center py-12">
    <Loader2 class="h-6 w-6 animate-spin text-muted-foreground" />
  </div>
{:else if loadError}
  <Card.Root variant="destructive">
    <Card.Content class="flex items-center gap-3 pt-6">
      <AlertCircle class="h-5 w-5 text-destructive" />
      <div>
        <p class="font-medium">Failed to load data sources</p>
        <p class="text-sm text-muted-foreground">{loadError}</p>
      </div>
    </Card.Content>
  </Card.Root>
{:else}
  <div class="@container space-y-8">
    <!-- Cloud Services (Connectors) -->
    {#if offeredConnectors.length > 0}
      <div class="space-y-3">
        <h2 class="text-sm font-medium text-muted-foreground flex items-center gap-2">
          <Cloud class="h-4 w-4" />
          Cloud services
        </h2>
        <div class="grid gap-3 @xl:grid-cols-2">
          {#each offeredConnectors as connector (connector.id)}
            {@const configured = connector.isConfigured ?? false}
            <Item
              variant={configured ? "success" : "outline"}
              size="lg"
              onclick={() => onSelectConnector(connector.id ?? "")}
            >
              <div
                class="flex h-10 w-10 shrink-0 items-center justify-center rounded-lg {configured
                  ? 'bg-success/10 text-success'
                  : 'bg-primary/10 text-primary'}"
              >
                <AppLogo icon={connector.icon} invertMode />
              </div>
              <div class="flex-1 min-w-0">
                <div class="flex items-center gap-2 flex-wrap">
                  <span class="font-medium">{connector.name}</span>
                  {#if isPlanned(connector.id)}
                    <Badge>In your plan</Badge>
                  {/if}
                  {#if configured}
                    <Badge variant="success">Connected</Badge>
                  {/if}
                </div>
                {#if connector.description}
                  <p class="text-sm text-muted-foreground line-clamp-1">
                    {connector.description}
                  </p>
                {/if}
              </div>
              <ChevronRight
                class="h-4 w-4 text-muted-foreground group-hover:text-foreground transition-colors shrink-0"
              />
            </Item>
          {/each}
        </div>
      </div>
    {/if}

    <!-- Phone Apps (Uploaders) -->
    {#if uploaderApps.length > 0}
      <div class="space-y-3">
        <div class="flex flex-col gap-3 @lg:flex-row @lg:items-center @lg:justify-between">
          <h2 class="text-sm font-medium text-muted-foreground flex items-center gap-2">
            <Smartphone class="h-4 w-4" />
            Phone apps
          </h2>
          {#if !signInRequiredForApps}
            <div class="flex flex-wrap items-center gap-1 shrink-0">
              <Button
                variant={platformFilter === "all" ? "default" : "outline"}
                size="sm"
                onclick={() => (platformFilter = "all")}
              >
                All
              </Button>
              <Button
                variant={platformFilter === UploaderPlatform.IOS ? "default" : "outline"}
                size="sm"
                onclick={() => (platformFilter = UploaderPlatform.IOS)}
              >
                <Apple class="h-3.5 w-3.5" />
                iOS
              </Button>
              <Button
                variant={platformFilter === UploaderPlatform.Android ? "default" : "outline"}
                size="sm"
                onclick={() => (platformFilter = UploaderPlatform.Android)}
              >
                <Smartphone class="h-3.5 w-3.5" />
                Android
              </Button>
            </div>
          {/if}
        </div>

        {#if signInRequiredForApps}
          <SignInGate reason="Sign in again to connect an app." />
        {:else}
          <div class="space-y-6">
            {#each groupedApps as group (group.category)}
              <div class="space-y-3">
                <h3 class="text-sm font-medium text-muted-foreground">{group.label}</h3>
                <div class="grid gap-3 @xl:grid-cols-2">
                  {#each group.apps as app (app.id)}
                    {@const detected = isDetected(app.id)}
                    <Item
                      variant={detected ? "success" : "outline"}
                      size="lg"
                      onclick={() => onSelectUploader(app)}
                    >
                      <div
                        class="flex h-10 w-10 shrink-0 items-center justify-center rounded-lg {detected
                          ? 'bg-success/10 text-success'
                          : 'bg-primary/10 text-primary'}"
                      >
                        <AppLogo icon={app.icon} invertMode />
                      </div>
                      <div class="flex-1 min-w-0">
                        <div class="flex items-center gap-2 flex-wrap">
                          <span class="font-medium">{app.name}</span>
                          {#if isPlanned(app.id)}
                            <Badge>In your plan</Badge>
                          {/if}
                          <Badge variant="outline">
                            {getPlatformLabel(app.platform)}
                          </Badge>
                          {#if detected}
                            <Badge variant="success">Connected</Badge>
                          {/if}
                        </div>
                        {#if getUploaderDescription(app)}
                          <p class="text-sm text-muted-foreground line-clamp-1">
                            {getUploaderDescription(app)}
                          </p>
                        {/if}
                      </div>
                      <ChevronRight
                        class="h-4 w-4 text-muted-foreground group-hover:text-foreground transition-colors shrink-0"
                      />
                    </Item>
                  {/each}
                </div>
              </div>
            {/each}
          </div>
        {/if}
      </div>
    {/if}

    <!-- Empty state when both are empty -->
    {#if offeredConnectors.length === 0 && uploaderApps.length === 0}
      <EmptyState
        art="plug"
        variant="card"
        title="No data sources available"
        body="There are no data sources available at this time."
      />
    {/if}
  </div>

  <!-- Skip link -->
  <div class="pt-4 text-center">
    <Button variant="link" size="inline" onclick={onSkip}>Skip for now</Button>
  </div>
{/if}
