<script lang="ts">
  import { unnamedLabel } from "#lib/components/alerts/alert-labels.svelte.js";
  import BellRing from "@lucide/svelte/icons/bell-ring";
  import { isoNow } from "#lib/utils/now.js";
  import { startQueries } from "#lib/utils/start-queries.js";
  import { formatClock } from "#lib/utils/formatting.js";
  import { goto } from "$app/navigation";
  import { page } from "$app/state";
  import { canChangeAlertRules } from "#lib/authorization/alert-rules.js";
  import { toast } from "svelte-sonner";
  import { remoteErrorMessage } from "#lib/api/remote-error.js";
  import { permissionGatedMutationError } from "#lib/forms/index.js";
  import {
    getRules,
    getSettingOptions,
    deleteRule,
    setRuleEnabled,
    testFire,
  } from "#lib/api/generated/alertRules.generated.remote.js";
  import {
    getActiveAlerts,
    getAlertHistory,
    acknowledge,
  } from "#lib/api/generated/alerts.generated.remote.js";

  import {
    get as getTenantAlertSettings,
    update as updateTenantAlertSettings,
  } from "#lib/api/generated/tenantAlertSettings.generated.remote.js";
  import type { AlertRuleResponse, TenantAlertSettingsResponse } from "@nocturne/api-client";

  import { Button } from "#lib/components/ui/button/index.js";
  import { Card, CardContent, CardHeader, CardTitle } from "#lib/components/ui/card/index.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import SettingsPageSkeleton from "#lib/components/settings/SettingsPageSkeleton.svelte";
  import Plus from "@lucide/svelte/icons/plus";
  import Volume2 from "@lucide/svelte/icons/volume-2";
  import AlertTriangle from "@lucide/svelte/icons/triangle-alert";
  import Check from "@lucide/svelte/icons/check";
  import ChevronRight from "@lucide/svelte/icons/chevron-right";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import { EmptyState } from "#lib/components/shared/index.js";
  import MessageCircle from "@lucide/svelte/icons/message-circle";
  import { resolve } from "$app/paths";

  import { conditionIssuesMessage } from "#lib/components/alerts/conditionIssues.svelte.js";
  import AlertMetBy from "#lib/components/alerts/AlertMetBy.svelte";
  import AlertRuleRow from "#lib/components/alerts/AlertRuleRow.svelte";
  import RelayFallbackCard from "#lib/components/alerts/RelayFallbackCard.svelte";
  import { getChannelStatuses } from "#lib/api/generated/systems.generated.remote.js";
  import ChannelsNotSent from "#lib/components/alerts/ChannelsNotSent.svelte";
  import { channelNotSentMessage } from "#lib/components/alerts/channelState.svelte.js";
  import DndNoticeStrip from "#lib/components/alerts/DndNoticeStrip.svelte";
  import { isDndInEffect, isDndManualActive } from "#lib/components/alerts/dnd.js";
  import { refreshOnReturn } from "#lib/utils/refresh-on-return.svelte.js";
  import { severity } from "#lib/components/alerts/severity.js";
  import { severityLabel } from "#lib/components/alerts/severityLabel.svelte.js";
  import { plural } from "#lib/utils/plural.js";

  // Every write on this page — rule toggle/delete/test-fire, acknowledge, and
  // clearing the manual mute — is gated on alerts.readwrite server-side.
  const canManageAlerts = $derived(canChangeAlertRules(page.data.effectivePermissions));

  const NEEDS_ALERTS_READWRITE = "Changing alerts requires the alerts.readwrite permission.";
  const mutationError = (err: unknown) => permissionGatedMutationError(err, NEEDS_ALERTS_READWRITE);

  // ---- Queries ----
  const rulesQuery = getRules();
  const settingOptionsQuery = getSettingOptions();
  const activeAlertsQuery = getActiveAlerts();
  // To the minute, so the server's render and the browser's ask for the same week.
  const weekStart = new Date(Math.floor(Date.now() / 60_000) * 60_000 - 7 * 24 * 60 * 60 * 1000);
  // Only the count is shown.
  const weekQuery = getAlertHistory({ page: 1, pageSize: 1, from: weekStart.toISOString() });
  const dndQuery = getTenantAlertSettings();
  const channelStatusQuery = getChannelStatuses();
  const usesFallback = $derived.by(() => {
    const used = new Set(
      (rulesQuery.current ?? []).flatMap((r) => (r.channels ?? []).map((c) => c.channelType))
    );
    return (channelStatusQuery.current?.channels ?? []).some(
      (c) => c.viaRelay || (c.fallsBack && used.has(c.channelType))
    );
  });
  startQueries(rulesQuery, activeAlertsQuery, weekQuery, dndQuery);
  refreshOnReturn(() => void dndQuery.refresh());

  // ---- Mutation state ----
  let togglingRuleId = $state<string | null>(null);
  let deletingRuleId = $state<string | null>(null);
  let testingRuleIds = $state<string[]>([]);
  let testNotSent = $state<{ ruleId: string; ruleName: string; messages: string[] } | null>(null);
  let latestTestFire = 0;
  let acknowledging = $state(false);
  let disablingDnd = $state(false);

  // ---- Mutations ----
  async function handleSetEnabled(ruleId: string, enabled: boolean): Promise<void> {
    togglingRuleId = ruleId;
    try {
      await setRuleEnabled({ id: ruleId, request: { enabled } });
    } catch (err) {
      toast.error(conditionIssuesMessage(err) ?? mutationError(err));
    } finally {
      togglingRuleId = null;
    }
  }

  async function handleDeleteRule(ruleId: string): Promise<void> {
    deletingRuleId = ruleId;
    if (testNotSent?.ruleId === ruleId) testNotSent = null;
    try {
      await deleteRule(ruleId);
    } catch (err) {
      toast.error(mutationError(err));
    } finally {
      deletingRuleId = null;
    }
  }

  async function handleTestFire(rule: AlertRuleResponse): Promise<void> {
    const ruleId = rule.id ?? "";
    const fire = ++latestTestFire;
    testingRuleIds = [...testingRuleIds, ruleId];
    testNotSent = null;
    try {
      const answer = await testFire(ruleId);
      if (fire === latestTestFire) {
        const channels = rule.channels ?? [];
        const messages = (answer.notSent ?? []).map((entry) =>
          channelNotSentMessage(entry, channels)
        );
        testNotSent = messages.length > 0 ? { ruleId, ruleName: rule.name ?? "", messages } : null;
      }
    } catch (err) {
      toast.error(mutationError(err));
    } finally {
      testingRuleIds = testingRuleIds.filter((id) => id !== ruleId);
    }
  }

  async function handleDisableDnd(current: TenantAlertSettingsResponse): Promise<void> {
    disablingDnd = true;
    try {
      // Clears the manual mute only; the configured quiet-hours window is left
      // in place.
      await updateTenantAlertSettings({
        dndManualActive: false,
        dndManualUntil: undefined,
        dndScheduleEnabled: current.dndScheduleEnabled,
        dndScheduleStart: current.dndScheduleStart,
        dndScheduleEnd: current.dndScheduleEnd,
      });
    } catch (err) {
      toast.error(mutationError(err));
    } finally {
      disablingDnd = false;
    }
  }

  async function handleAcknowledge(): Promise<void> {
    acknowledging = true;
    try {
      // Optimistically badge every unacknowledged excursion so the card updates
      // at once; the command's GetActiveAlerts invalidation reconciles it in the
      // same round-trip (same pattern as createAlertActions).
      await acknowledge({}).updates(
        activeAlertsQuery.withOverride((current) =>
          (current ?? []).map((a) => (a.acknowledgedAt ? a : { ...a, acknowledgedAt: isoNow() }))
        )
      );
    } catch (err) {
      toast.error(mutationError(err));
    } finally {
      acknowledging = false;
    }
  }

  function newRule(): void {
    goto(resolve("alerts/new"));
  }

  function openRule(rule: AlertRuleResponse): void {
    goto(resolve(`alerts/${rule.id}`));
  }
</script>

<svelte:head>
  <title>Alerts · Nocturne</title>
</svelte:head>

<div class="@container container mx-auto max-w-5xl p-3 @md:p-6 space-y-6">
  <!-- Header -->
  <div class="flex flex-wrap items-start justify-between gap-3">
    <div class="flex items-center gap-3">
      <div class="flex h-12 w-12 items-center justify-center rounded-xl bg-primary/10">
        <BellRing class="size-6 text-primary" />
      </div>
      <div>
        <h1 class="text-2xl font-bold tracking-tight">Alerts</h1>
        <p class="text-sm text-muted-foreground">
          Rules that decide when, how, and where you are notified.
        </p>
      </div>
    </div>
    <div class="flex flex-wrap items-center gap-2">
      <Button variant="outline" href={resolve("alerts/sounds")}>
        <Volume2 class="h-4 w-4 mr-2" /> Sounds
      </Button>
      <Button variant="outline" href={resolve("alerts/in-app-alarm")}>
        <BellRing class="h-4 w-4 mr-2" /> In-app alarm
      </Button>
      {#if canManageAlerts}
        <Button onclick={newRule}><Plus class="h-4 w-4 mr-2" /> New alert</Button>
      {/if}
    </div>
  </div>

  <svelte:boundary>
    {#snippet pending()}
      <SettingsPageSkeleton cardCount={3} />
    {/snippet}

    {#snippet failed(error)}
      <Card variant="destructive">
        <CardContent class="flex items-center gap-3">
          <AlertTriangle class="h-5 w-5 shrink-0 text-destructive" />
          <div>
            <p class="font-medium">Failed to load alerts</p>
            <p class="text-sm text-muted-foreground">
              {remoteErrorMessage(error, "Unknown error")}
            </p>
          </div>
        </CardContent>
      </Card>
    {/snippet}

    {@const rules = (await rulesQuery) ?? []}
    {@const activeAlerts = (await activeAlertsQuery) ?? []}
    {@const firedThisWeek = (await weekQuery)?.startedCount ?? 0}
    {@const dnd = (await dndQuery) ?? null}
    {@const enabledCount = rules.filter((r) => r.isEnabled).length}
    {@const totalCount = rules.length}
    {@const ruleNamesById = new Map(rules.map((r) => [r.id ?? "", r.name ?? unnamedLabel()]))}
    {@const needsReview = rules.filter(
      (r) => (r.reviewReasons?.length ?? 0) > 0 || (r.conditionIssues?.length ?? 0) > 0
    ).length}

    {#if needsReview > 0 && canManageAlerts}
      <div
        role="status"
        class="flex items-center gap-3 rounded-lg border px-4 py-3 {severity('warning', 'strip')}"
      >
        <AlertTriangle class="h-4 w-4 shrink-0" aria-hidden="true" />
        <p class="text-sm font-medium">
          {plural(needsReview, ["# alert rule needs review.", "# alert rules need review."])}
          Some rules were created in an older format. An update changed or turned off some of them.
          For others, the conditions possibly do not alert as set. Each one is marked below.
        </p>
      </div>
    {/if}

    {#if rules.length > 0 && !rules.some((r) => r.coversLow)}
      <div
        role="status"
        class="flex items-center gap-3 rounded-lg border px-4 py-3 {severity('warning', 'strip')}"
      >
        <AlertTriangle class="h-4 w-4 shrink-0" aria-hidden="true" />
        <p class="flex-1 text-sm font-medium">
          No alert is on for low glucose. Nocturne will not tell you when glucose is low.
        </p>
        {#if canManageAlerts}
          <Button type="button" variant="outline" size="sm" onclick={newRule}>
            <Plus class="h-4 w-4 mr-2" /> Add a low alert
          </Button>
        {/if}
      </div>
    {/if}

    {#if dnd && isDndInEffect(dnd)}
      <DndNoticeStrip
        onDisableDnd={
          canManageAlerts && isDndManualActive(dnd) ? () => handleDisableDnd(dnd) : undefined
        }
        {disablingDnd}
      />
    {/if}

    <!-- Stat row -->
    <div class="grid gap-3 @md:grid-cols-3">
      <Card>
        <CardContent>
          <p class="text-xs uppercase tracking-wider text-muted-foreground">Rules enabled</p>
          <p class="mt-1 text-2xl font-bold tabular-nums">
            {enabledCount}<span class="text-muted-foreground text-base font-normal">
              / {totalCount}
            </span>
          </p>
        </CardContent>
      </Card>
      <Card>
        <CardContent>
          <p class="text-xs uppercase tracking-wider text-muted-foreground">Active now</p>
          <p class="mt-1 text-2xl font-bold tabular-nums">{activeAlerts.length}</p>
        </CardContent>
      </Card>
      <a
        href={resolve("alerts/history")}
        class="block rounded-xl focus-visible:outline-hidden focus-visible:ring-2 focus-visible:ring-ring"
      >
        <Card interactive>
          <CardContent>
            <p class="text-xs uppercase tracking-wider text-muted-foreground">Fired this week</p>
            <p class="mt-1 text-2xl font-bold tabular-nums">
              {firedThisWeek}
            </p>
          </CardContent>
        </Card>
      </a>
    </div>

    <!-- Active alerts on this page, beside the app-wide AlertBanner and
         CriticalAlertTakeover. -->
    {#if activeAlerts.length > 0}
      <Card variant="destructive">
        <CardHeader>
          <div class="flex flex-col gap-2 @sm:flex-row @sm:items-center @sm:justify-between">
            <CardTitle variant="destructive" class="flex min-w-0 items-center gap-2">
              <AlertTriangle class="h-5 w-5 shrink-0" />
              <span class="truncate">Active alerts ({activeAlerts.length})</span>
            </CardTitle>
            {#if canManageAlerts}
              <Button
                class="@sm:shrink-0"
                variant="outline"
                size="sm"
                onclick={handleAcknowledge}
                disabled={acknowledging || activeAlerts.every((a) => a.acknowledgedAt)}
              >
                {#if acknowledging}
                  <Loader2 class="h-4 w-4 mr-2 animate-spin" />
                {:else}
                  <Check class="h-4 w-4 mr-2" />
                {/if}
                Acknowledge all
              </Button>
            {/if}
          </div>
        </CardHeader>
        <CardContent class="space-y-2">
          {#each activeAlerts as a (a.id)}
            <div class="flex items-center gap-3 rounded-md border bg-background p-3">
              <span
                class="h-2 w-2 shrink-0 rounded-full color-key {severity(a.severity, 'dot')}"
                aria-hidden="true"
              ></span>
              <div class="flex-1 min-w-0">
                <p class="text-sm font-medium truncate">
                  <span class="text-muted-foreground text-xs uppercase tracking-wider">
                    {severityLabel(a.severity)}
                  </span>
                  {a.ruleName ?? "Alert"}
                </p>
                <p class="text-xs text-muted-foreground">
                  Since {a.startedAt ? formatClock(a.startedAt, { seconds: true }) : "—"}
                </p>
                <AlertMetBy points={a.metBy} class="text-muted-foreground" />
              </div>
              {#if a.acknowledgedAt}
                <Badge variant="secondary" class="shrink-0">Acknowledged</Badge>
              {:else if a.snoozedUntil}
                <Badge variant="outline" class="shrink-0">
                  Snoozed until {formatClock(a.snoozedUntil)}
                </Badge>
              {:else if a.silencedAt}
                <Badge variant="outline" class="shrink-0" data-testid="alert-silent">Silent</Badge>
              {:else if a.heldByDoNotDisturb}
                <Badge variant="outline" class="shrink-0" data-testid="alert-held-by-dnd">
                  Held by Do Not Disturb
                </Badge>
              {/if}
            </div>
          {/each}
        </CardContent>
      </Card>
    {/if}

    <!-- Rules table -->
    <Card>
      <CardHeader>
        <CardTitle>Alert rules</CardTitle>
      </CardHeader>
      <CardContent class="space-y-3">
        {#if testNotSent}
          <ChannelsNotSent
            heading={`The test alert for ${testNotSent.ruleName} did not go to every channel.`}
            messages={testNotSent.messages}
          />
        {/if}
        {#if rules.length === 0}
          <EmptyState
            art="alarm-bell"
            variant="outline"
            title="No alerts yet"
            body={
              canManageAlerts
                ? "Add an alert so Nocturne can notify you when glucose goes out of range."
                : "There are no alert rules, so Nocturne does not notify you when glucose goes out of range."
            }
            action={canManageAlerts ? newRuleAction : undefined}
          />
          {#snippet newRuleAction()}
            <Button size="sm" onclick={newRule}><Plus class="h-4 w-4 mr-2" /> New alert</Button>
          {/snippet}
        {:else}
          <div class="space-y-2">
            {#each rules as rule (rule.id)}
              <AlertRuleRow
                {rule}
                canManage={canManageAlerts}
                isToggling={togglingRuleId === rule.id}
                isDeleting={deletingRuleId === rule.id}
                isTesting={testingRuleIds.includes(rule.id ?? "")}
                onSetEnabled={(enabled) => handleSetEnabled(rule.id ?? "", enabled)}
                onOpen={() => openRule(rule)}
                onDelete={() => handleDeleteRule(rule.id ?? "")}
                onTestFire={() => handleTestFire(rule)}
                resolveAlertName={(id) => ruleNamesById.get(id)}
                options={settingOptionsQuery.current}
              />
            {/each}
          </div>
        {/if}
      </CardContent>
    </Card>

    <RelayFallbackCard canEdit={canManageAlerts} used={usesFallback} />

    <!-- Lives here because it answers this page's "where you're notified". -->
    <Card>
      <CardHeader>
        <CardTitle>Where alerts reach you</CardTitle>
      </CardHeader>
      <CardContent>
        <a
          href={resolve("settings/integrations/chat")}
          class="flex items-center justify-between rounded-lg border p-4 transition-colors hover:bg-accent"
        >
          <div class="flex items-center gap-3">
            <div class="flex h-10 w-10 items-center justify-center rounded-md bg-muted">
              <MessageCircle class="h-5 w-5" />
            </div>
            <div>
              <p class="font-medium">Chat accounts</p>
              <p class="text-sm text-muted-foreground">
                Link a chat account to receive alerts and use the Nocturne bot
              </p>
            </div>
          </div>
          <ChevronRight class="h-4 w-4 text-muted-foreground" />
        </a>
      </CardContent>
    </Card>
  </svelte:boundary>
</div>
