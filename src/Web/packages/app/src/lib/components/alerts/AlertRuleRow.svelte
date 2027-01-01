<script lang="ts">
  import { unnamedLabel } from "./alert-labels.svelte";
  import type { AlertRuleResponse, AlertRuleSettingOptionsResponse } from "@nocturne/api-client";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import { Switch } from "#lib/components/ui/switch/index.js";
  import { ConfirmDialog } from "#lib/components/ui/confirm-dialog/index.js";
  import * as DropdownMenu from "#lib/components/ui/dropdown-menu/index.js";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import Pencil from "@lucide/svelte/icons/pencil";
  import Trash2 from "@lucide/svelte/icons/trash-2";
  import Zap from "@lucide/svelte/icons/zap";
  import MoreHorizontal from "@lucide/svelte/icons/ellipsis";
  import AlertTriangle from "@lucide/svelte/icons/triangle-alert";
  import Hand from "@lucide/svelte/icons/hand";
  import Hourglass from "@lucide/svelte/icons/hourglass";
  import { heldBackText, holdFactLines, holdSinceText } from "./holdText.svelte";
  import { ruleReviewMessage } from "./ruleReview";
  import { summarizeCondition, type SummarizeContext } from "./summarizeCondition.svelte";
  import { severity } from "./severity";
  import { severityLabel } from "./severityLabel.svelte";
  import { nodeFromApi } from "./types";
  import { endsLowCover, lastLowCoverMessage } from "./lastLowCover.svelte";
  import { conditionLabel } from "./conditionLabel.svelte";
  import { findChannelMeta } from "./channelMeta";
  import { channelLabel } from "./channelText.svelte";
  import { channelsNotSendingMessage, isNotSending } from "./channelState.svelte";

  interface Props {
    rule: AlertRuleResponse;
    /** Whether the viewer can change rules; gates the actions, and the text that says what to do. */
    canManage: boolean;
    isToggling: boolean;
    isDeleting: boolean;
    isTesting: boolean;
    onSetEnabled: (enabled: boolean) => void;
    /** Opens the rule, which a viewer who cannot change it can still read. */
    onOpen: () => void;
    onDelete: () => void;
    onTestFire: () => void;
    /** Lookup map for `alert_state` references in the rule chip. */
    resolveAlertName?: (id: string) => string | undefined;
    /** The limits the engine holds a repeat to; they name the limit in a stored repeat issue. */
    options?: AlertRuleSettingOptionsResponse;
  }

  let {
    rule,
    canManage,
    isToggling,
    isDeleting,
    isTesting,
    onSetEnabled,
    onOpen,
    onDelete,
    onTestFire,
    resolveAlertName,
    options,
  }: Props = $props();

  // Reconstruct the editor-side ConditionNode from the API's flat
  // (conditionType, conditionParams) pair so we can render a human chip via
  // summarizeCondition. Defensive against malformed rows: if reconstruction
  // fails we fall back to the condition-type label.
  let chip = $derived(
    (() => {
      const node = nodeFromApi(rule.conditionType, rule.conditionParams);
      const ctx: SummarizeContext = { resolveAlertName };
      return node ? summarizeCondition(node, ctx) : conditionLabel(rule.conditionType);
    })()
  );

  let severityClass = $derived(severity(rule.severity, "dot"));

  let notSending = $derived(
    channelsNotSendingMessage((rule.channels ?? []).filter(isNotSending).length)
  );

  let confirmingDisable = $state(false);

  // The switch stays where the server last put it until the change is confirmed.
  function requestEnabled(enabled: boolean): void {
    if (endsLowCover(rule) && !enabled) {
      confirmingDisable = true;
    } else {
      onSetEnabled(enabled);
    }
  }

  let attention = $derived(ruleReviewMessage(rule, canManage, options));
</script>

<div
  class="@container flex items-center gap-3 rounded-md border bg-background px-4 py-3 {!rule.isEnabled
    ? 'opacity-60'
    : ''}"
>
  <!-- Severity dot -->
  <span
    class="h-2.5 w-2.5 shrink-0 rounded-full color-key {severityClass}"
    aria-label="Severity: {severityLabel(rule.severity ?? 'warning')}"
  ></span>

  <!-- Identity + condition summary chip -->
  <div class="min-w-0 flex-1">
    <div class="flex items-center gap-2">
      <Button variant="link" size="inline" class="min-w-0 shrink" onclick={onOpen}>
        <span class="truncate">{rule.name ?? unnamedLabel()}</span>
      </Button>
      {#if !rule.isEnabled}
        <Badge variant="secondary" size="sm">Disabled</Badge>
      {/if}
      {#if rule.managedBy}
        <Badge variant="secondary" size="sm">Managed by tracker</Badge>
      {/if}
      {#if attention}
        <Badge variant="warning" size="sm">Needs review</Badge>
      {/if}
      {#if rule.hold}
        <Badge variant="warning" size="sm">Waiting</Badge>
      {/if}
      {#if rule.heldBackBy?.length}
        <Badge variant="secondary" size="sm">Held back</Badge>
      {/if}
    </div>
    <div class="truncate text-xs text-muted-foreground" title={chip}>
      {chip || "No condition configured"}
    </div>
    {#if attention}
      <p class="mt-1 flex items-start gap-1.5 text-xs text-warning">
        <AlertTriangle class="mt-0.5 h-3 w-3 shrink-0" aria-hidden="true" />
        <span>{attention}</span>
      </p>
    {/if}
    {#if notSending}
      <p class="mt-1 flex items-start gap-1.5 text-xs text-status-warning">
        <AlertTriangle class="mt-0.5 h-3 w-3 shrink-0" aria-hidden="true" />
        <span>{notSending}</span>
      </p>
    {/if}
    {#if rule.leftOnRelay}
      <p
        class="mt-1 flex items-start gap-1.5 text-xs text-status-warning"
        data-testid="rule-left-on-relay"
      >
        <AlertTriangle class="mt-0.5 h-3 w-3 shrink-0" aria-hidden="true" />
        <span>
          This urgent low alert first goes only to channels that use Nocturne Relay.
          {#if canManage}
            Add a channel that does not use Nocturne Relay.
          {/if}
        </span>
      </p>
    {/if}
    {#if rule.hold}
      <div
        class="mt-1 flex items-start gap-1.5 text-xs text-status-warning"
        data-testid="rule-hold"
      >
        <Hourglass class="mt-0.5 h-3 w-3 shrink-0" aria-hidden="true" />
        <div>
          <p>{holdSinceText(rule.hold)}</p>
          {#each holdFactLines(rule.hold) as line (line)}
            <p>{line}</p>
          {/each}
        </div>
      </div>
    {/if}
    {#if rule.heldBackBy?.length}
      <div
        class="mt-1 flex items-start gap-1.5 text-xs text-muted-foreground"
        data-testid="rule-held-back"
      >
        <Hand class="mt-0.5 h-3 w-3 shrink-0" aria-hidden="true" />
        <div>
          {#each rule.heldBackBy as holdBack (holdBack.alertRuleId)}
            <p>{heldBackText(holdBack)}</p>
          {/each}
        </div>
      </div>
    {/if}
  </div>

  <!-- Channel icons -->
  {#if rule.channels && rule.channels.length > 0}
    <div class="hidden items-center gap-1 @sm:flex" aria-label="Channels">
      {#each rule.channels.slice(0, 4) as ch (ch.id)}
        {@const meta = findChannelMeta(ch.channelType)}
        <span class="relative">
          <span
            class="grid h-6 w-6 place-items-center rounded bg-muted text-muted-foreground overflow-hidden"
            title={ch.destinationLabel ?? (meta ? channelLabel(meta.type) : ch.channelType) ?? ""}
          >
            {#if meta?.logo}
              <img src={meta.logo} alt="" class="h-4 w-4 object-contain" />
            {:else if meta?.icon}
              {@const G = meta.icon}
              <G class="h-3 w-3" />
            {/if}
          </span>
          {#if isNotSending(ch)}
            <AlertTriangle
              class="absolute -right-1 -top-1 h-3 w-3 text-status-warning"
              aria-hidden="true"
              data-testid="channel-not-sending"
            />
          {/if}
        </span>
      {/each}
      {#if rule.channels.length > 4}
        <span class="text-xs text-muted-foreground">+{rule.channels.length - 4}</span>
      {/if}
    </div>
  {/if}

  <!-- Per-row actions -->
  <div class="flex items-center gap-1 shrink-0">
    {#if canManage}
      <Switch
        bind:checked={() => rule.isEnabled ?? false, requestEnabled}
        disabled={isToggling}
        aria-label="Enable rule"
      />
      <ConfirmDialog
        bind:open={confirmingDisable}
        title={`Disable "${rule.name}"?`}
        confirmLabel="Disable"
        destructive
        busy={isToggling}
        onConfirm={() => onSetEnabled(false)}
      >
        {#snippet description()}
          {lastLowCoverMessage()}
        {/snippet}
      </ConfirmDialog>
      <DropdownMenu.Root>
        <DropdownMenu.Trigger>
          {#snippet child({ props }: { props: Record<string, unknown> })}
            <Button
              {...props}
              type="button"
              variant="ghost"
              size="icon-sm"
              aria-label="Row actions"
            >
              <MoreHorizontal class="h-4 w-4" />
            </Button>
          {/snippet}
        </DropdownMenu.Trigger>
        <DropdownMenu.Content align="end">
          <DropdownMenu.Item onclick={onOpen}>
            <Pencil class="h-4 w-4 mr-2" /> Edit
          </DropdownMenu.Item>
          <DropdownMenu.Item onclick={onTestFire} disabled={isTesting || !rule.isEnabled}>
            {#if isTesting}
              <Loader2 class="h-4 w-4 mr-2 animate-spin" />
            {:else}
              <Zap class="h-4 w-4 mr-2" />
            {/if}
            Test fire
          </DropdownMenu.Item>
          <!-- Managed rules live and die with their tracker threshold (the server
               returns 409 on DELETE) — hide the delete action; editing channels
               etc. stays available. -->
          {#if !rule.managedBy}
            <DropdownMenu.Separator />
            <ConfirmDialog
              title={`Delete "${rule.name}"?`}
              confirmLabel="Delete"
              busy={isDeleting}
              onConfirm={onDelete}
            >
              {#snippet trigger(props)}
                <DropdownMenu.Item
                  {...props}
                  variant="destructive"
                  onSelect={(e: Event) => e.preventDefault()}
                >
                  <Trash2 class="h-4 w-4 mr-2" /> Delete
                </DropdownMenu.Item>
              {/snippet}
              {#snippet description()}
                {#if endsLowCover(rule)}
                  {lastLowCoverMessage()}
                {/if}
                This rule will stop firing immediately. Existing alert history is preserved. This
                action cannot be undone.
              {/snippet}
            </ConfirmDialog>
          {/if}
        </DropdownMenu.Content>
      </DropdownMenu.Root>
    {/if}
  </div>
</div>
