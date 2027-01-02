<script lang="ts">
  import { unnamedLabel } from "#lib/components/alerts/alert-labels.svelte.js";
  import { formatDayTime } from "#lib/utils/formatting.js";
  import { toDayString } from "#lib/utils/date-range.js";
  import { chartTimeHref } from "#lib/components/dashboard/glucose-chart/day-in-review.js";
  import { page } from "$app/state";
  import { canChangeAlertRules } from "#lib/authorization/alert-rules.js";
  import { goto } from "$app/navigation";
  import { resolve } from "$app/paths";
  import { untrack } from "svelte";
  import { SvelteSet } from "svelte/reactivity";
  import {
    getRule,
    getRules,
    getSettingOptions,
    updateRule,
    keepChannel,
    deleteRule,
    testFire,
  } from "#lib/api/generated/alertRules.generated.remote.js";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import { isRuleChanged, ruleRefusalCodes } from "#lib/components/alerts/ruleRefusal.svelte.js";
  import { toast } from "svelte-sonner";
  import {
    conditionIssuesMessage,
    renotifyIntervalRefusal,
  } from "#lib/components/alerts/conditionIssues.svelte.js";
  import { partsToChangeMessage } from "#lib/components/alerts/reviewReason.svelte.js";
  import {
    partIsChanged,
    partIsSetAgain,
    partsToChange,
    partValues,
    reviewAllowsUnchangedSave,
    ruleReviewMessage,
    type RulePart,
  } from "#lib/components/alerts/ruleReview.js";
  import {
    heldBackText,
    holdFactLines,
    holdSinceText,
  } from "#lib/components/alerts/holdText.svelte.js";
  import Hand from "@lucide/svelte/icons/hand";
  import Hourglass from "@lucide/svelte/icons/hourglass";
  import TriangleAlert from "@lucide/svelte/icons/triangle-alert";
  import { getAlertHistory } from "#lib/api/generated/alerts.generated.remote.js";
  import { z } from "zod";
  import { AlertRuleSeverity, DndScope } from "@nocturne/api-client";
  import type { HistoryExcursionResponse } from "@nocturne/api-client";

  import { Button } from "#lib/components/ui/button/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Textarea } from "#lib/components/ui/textarea/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import { Switch } from "#lib/components/ui/switch/index.js";
  import { Checkbox } from "#lib/components/ui/checkbox/index.js";
  import {
    Card,
    CardContent,
    CardHeader,
    CardTitle,
    CardDescription,
  } from "#lib/components/ui/card/index.js";
  import * as Select from "#lib/components/ui/select/index.js";
  import * as Dialog from "#lib/components/ui/dialog/index.js";
  import { ConfirmDialog } from "#lib/components/ui/confirm-dialog/index.js";
  import { Skeleton } from "#lib/components/ui/skeleton/index.js";
  import ArrowLeft from "@lucide/svelte/icons/arrow-left";
  import Save from "@lucide/svelte/icons/save";
  import Trash2 from "@lucide/svelte/icons/trash-2";
  import Send from "@lucide/svelte/icons/send";
  import Check from "@lucide/svelte/icons/check";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import HistoryIcon from "@lucide/svelte/icons/history";
  import PlayCircle from "@lucide/svelte/icons/circle-play";
  import CalendarDays from "@lucide/svelte/icons/calendar-days";

  import { EditorActionBar } from "#lib/components/layout/index.js";
  import { EmptyState, ReadFailed, ReadPending } from "#lib/components/shared/index.js";
  import ConditionNumberInput from "#lib/components/alerts/ConditionNumberInput.svelte";
  import RuleBuilder from "#lib/components/alerts/RuleBuilder.svelte";
  import AutoResolveSection from "#lib/components/alerts/AutoResolveSection.svelte";
  import ChannelsSection from "#lib/components/alerts/ChannelsSection.svelte";
  import ChannelsNotSent from "#lib/components/alerts/ChannelsNotSent.svelte";
  import { channelNotSentMessage } from "#lib/components/alerts/channelState.svelte.js";
  import AdvancedSection from "#lib/components/alerts/AdvancedSection.svelte";
  import SupersedesSection from "#lib/components/alerts/SupersedesSection.svelte";
  import RepeatSection from "#lib/components/alerts/RepeatSection.svelte";
  import ReplayPanel from "#lib/components/alerts/ReplayPanel.svelte";
  import HistoryCheck from "#lib/components/alerts/HistoryCheck.svelte";
  import OpenOnlyWarning from "#lib/components/alerts/OpenOnlyWarning.svelte";
  import OpenStates from "#lib/components/alerts/OpenStates.svelte";
  import { statesRead } from "#lib/components/alerts/ruleTree.js";
  import AlertFallbacks from "#lib/components/alerts/AlertFallbacks.svelte";
  import AlertMetBy from "#lib/components/alerts/AlertMetBy.svelte";
  import AlertTimeline from "#lib/components/alerts/AlertTimeline.svelte";
  import { severity } from "#lib/components/alerts/severity.js";
  import { endsLowCover, lastLowCoverMessage } from "#lib/components/alerts/lastLowCover.svelte.js";
  import {
    severityDescription,
    severityLabel,
  } from "#lib/components/alerts/severityLabel.svelte.js";
  import {
    parseRule,
    passesDnd,
    buildBody,
    freshnessIssue,
    hasUnreadState,
    markChannelsSaved,
    markSaved,
    renotifyIssue,
    toReplayRule,
    validateChannels,
    type RuleEditorState,
  } from "#lib/components/alerts/types.js";
  import UnsavedGuard from "#lib/components/shared/UnsavedGuard.svelte";

  // ---- Page state ------------------------------------------------------
  let ruleId = $derived(page.params.id ?? "");
  const reviewHref = $derived(chartTimeHref());
  const canChange = $derived(canChangeAlertRules(page.data.effectivePermissions));

  let saving = $state(false);
  let keeping = $state(false);
  let deleting = $state(false);
  let testingSaved = $state(false);
  let testSent = $state(false);
  let testNotSent = $state<string[]>([]);
  let error = $state<string | null>(null);
  let changedElsewhere = $state(false);
  let confirmingDisable = $state(false);
  let confirmingDelete = $state(false);

  let editor = $state<RuleEditorState>(parseRule(null));
  let seededId = $state<string | null>(null);
  // As text, so that no edit in the editor can reach it.
  let savedBody = $state<string | null>(null);
  /** The version the editor holds, which a save sends so that it undoes no change made since. */
  let savedVersion: string | undefined;
  let savedEnabled = $state(true);
  const isDirty = $derived(
    savedBody === null ||
      JSON.stringify(buildBody(editor)) !== savedBody ||
      hasUnreadState(editor.channels)
  );

  // Queries — fire on the server during SSR, results land in cache for hydration.
  const rulesQuery = getRules();
  const settingOptionsQuery = getSettingOptions();
  const ruleQuery = $derived(getRule(ruleId));

  let refusedInterval = $state<{
    minutes: number | undefined;
    sentence: string;
  } | null>(null);
  const intervalRefusal = $derived(
    refusedInterval !== null && refusedInterval.minutes === editor.renotify?.intervalMinutes
      ? refusedInterval.sentence
      : undefined
  );

  const historyQuery = $derived(getAlertHistory({ page: 1, pageSize: 25, alertRuleId: ruleId }));

  const otherRules = $derived((rulesQuery.current ?? []).filter((r) => r.id !== ruleId));
  const availableRules = $derived<{ id: string; name: string }[]>(
    otherRules.map((r) => ({ id: r.id ?? "", name: r.name ?? unnamedLabel() }))
  );
  const history = $derived<HistoryExcursionResponse[]>(historyQuery.current?.items ?? []);

  // Ready once the rule has seeded the editor, not when `ruleQuery.current` is set: the derived
  // can re-run and hand the template a fresh query that never starts, while the seeding effect
  // below has already read the loaded one (#1751).
  const loading = $derived(rulesQuery.current === undefined || seededId !== ruleId);

  // The list holds the same rule, for when the template has the query that never starts.
  const storedRule = $derived(
    ruleQuery.current ?? rulesQuery.current?.find((r) => r.id === ruleId)
  );
  const review = $derived(ruleReviewMessage(storedRule, canChange, settingOptionsQuery.current));
  /**
   * The parts that must change before a save, as the rule was when it filled the form: a later
   * answer can say that the rule is repaired while the form still holds a stand-in.
   */
  let toChange = $state.raw<RulePart[]>([]);
  let loadedValues = $state.raw<ReturnType<typeof partValues> | null>(null);
  /** The parts the person set since the form was filled, also when they hold the same again. */
  const setAgain = new SvelteSet<RulePart>();
  const values = $derived(toChange.length === 0 ? null : partValues(editor));
  const unchangedParts = $derived.by(() => {
    if (loadedValues === null || values === null) return [];
    const [loaded, now] = [loadedValues, values];
    return toChange.filter((part) => !setAgain.has(part) && !partIsChanged(part, loaded, now));
  });
  $effect(() => {
    if (loadedValues === null || values === null) return;
    for (const part of toChange) if (partIsSetAgain(part, loadedValues, values)) setAgain.add(part);
  });
  const saveBlocked = $derived(canChange && !loading && unchangedParts.length > 0);
  const canSave = $derived(
    unchangedParts.length === 0 &&
      (isDirty || toChange.length > 0 || reviewAllowsUnchangedSave(storedRule))
  );

  const readStates = $derived(
    statesRead([
      editor.condition,
      editor.autoResolveCondition,
      ...editor.clientConfig.snooze.conditions,
    ])
  );

  // Replay dialog state — opened either by the "Test alert" button (no preset)
  // or by clicking a historic firing (preset to that day).
  let replayOpen = $state(false);
  let replayInitialDate = $state<string | undefined>(undefined);

  // Smart-snooze controls — driven by the snooze sub-tree on clientConfig.
  let smartSnoozeOn = $derived(editor.clientConfig.snooze.smartSnooze);
  let smartSnoozeMinutes = $derived(editor.clientConfig.snooze.smartSnoozeExtendMinutes);

  // Seed the editor state from the loaded rule once per ruleId. Rebuilds when
  // the route param changes (e.g. navigating from /alerts/foo to /alerts/bar).
  $effect(() => {
    if (seededId === ruleId) return;
    const rule = ruleQuery.current;
    if (rule === undefined) return;
    untrack(() => {
      editor = parseRule(rule ?? null);
      savedBody = JSON.stringify(buildBody(editor));
      savedVersion = rule?.version;
      toChange = partsToChange(rule ?? undefined);
      loadedValues = partValues(editor);
      setAgain.clear();
      savedEnabled = editor.isEnabled;
      seededId = ruleId;
      refusedInterval = null;
      error = null;
      changedElsewhere = false;
    });
  });

  /** Fills the editor with the alert as it is stored now. */
  async function loadAgain(): Promise<void> {
    try {
      await ruleQuery.refresh();
      seededId = null;
    } catch (e) {
      error = describeSubmitError(e, "Failed to load the alert. Try again.");
    }
  }

  // ---- Save ------------------------------------------------------------

  const lastLowCover = $derived(endsLowCover(ruleQuery.current));

  function requestSave(): void {
    if (lastLowCover && savedEnabled && !editor.isEnabled) {
      confirmingDisable = true;
    } else {
      void save();
    }
  }

  async function save(): Promise<void> {
    const issue =
      validateChannels(editor.channels) ??
      freshnessIssue(editor, settingOptionsQuery.current) ??
      renotifyIssue(editor, settingOptionsQuery.current);
    if (issue) {
      error = issue;
      return;
    }
    saving = true;
    error = null;
    changedElsewhere = false;
    refusedInterval = null;
    const id = ruleId;
    // The person can go on editing, or open another alert, until the answer comes.
    const sent = $state.snapshot(editor);
    try {
      const request = { ...buildBody(sent), version: savedVersion };
      const stored = await updateRule({ id, request });
      if (seededId === id) {
        savedVersion = stored?.version;
        markSaved(editor, sent);
        markSaved(sent, sent);
        markChannelsSaved(editor, sent, stored?.channels);
        markChannelsSaved(sent, sent, stored?.channels);
        savedBody = JSON.stringify(buildBody(sent));
        savedEnabled = sent.isEnabled;
        toChange = [];
      }
      toast.success("Alert saved");
    } catch (e) {
      const refusal =
        conditionIssuesMessage(e, settingOptionsQuery.current) ??
        describeSubmitError(e, "Failed to save the alert rule. Try again.", ruleRefusalCodes(e));
      if (seededId !== id) {
        toast.error(`${sent.name || unnamedLabel()}: ${refusal}`);
        return;
      }
      error = refusal;
      changedElsewhere = isRuleChanged(e);
      const sentence = renotifyIntervalRefusal(e, settingOptionsQuery.current);
      refusedInterval =
        sentence === null ? null : { minutes: sent.renotify?.intervalMinutes, sentence };
    } finally {
      saving = false;
    }
  }

  async function keepStopped(channelId: string) {
    keeping = true;
    try {
      return (await keepChannel({ ruleId, channelId })).channels;
    } finally {
      keeping = false;
    }
  }

  async function destroy(): Promise<void> {
    deleting = true;
    error = null;
    try {
      await deleteRule(ruleId);
      await goto(resolve("alerts"));
    } catch (e) {
      error = describeSubmitError(e, "Failed to delete the alert rule. Try again.");
    } finally {
      deleting = false;
    }
  }

  // ---- Test fire -------------------------------------------------------

  async function fireSaved(): Promise<void> {
    testingSaved = true;
    testSent = false;
    testNotSent = [];
    error = null;
    try {
      const answer = await testFire(ruleId);
      const channels = ruleQuery.current?.channels ?? [];
      testNotSent = (answer.notSent ?? []).map((entry) => channelNotSentMessage(entry, channels));
      testSent = true;
    } catch (e) {
      error = describeSubmitError(e, "Failed to send a test alert. Try again.");
    } finally {
      testingSaved = false;
    }
  }

  function openReplay(startedAt?: string | Date): void {
    replayInitialDate = startedAt === undefined ? undefined : toDayString(new Date(startedAt));
    replayOpen = true;
  }

  function formatHistoryRow(at: Date | string | undefined): string {
    if (!at) return "—";
    const d = at instanceof Date ? at : new Date(at);
    if (Number.isNaN(d.getTime())) return "—";
    return formatDayTime(d);
  }

  // ---- Severity ---------------------------------------------------------

  const severityOptions = [
    { value: AlertRuleSeverity.Info, label: "Info" },
    { value: AlertRuleSeverity.Warning, label: "Warning" },
    { value: AlertRuleSeverity.Critical, label: "Critical" },
  ];

  // ---- Smart snooze -----------------------------------------------------

  /**
   * Snapshot the editor state into the dry-run rule shape, from the same body a save sends.
   * Re-evaluated each time Run is pressed so unsaved edits between presses are picked up.
   */
  const severitySchema = z.enum(AlertRuleSeverity);

  function buildReplayRule() {
    return toReplayRule(
      editor,
      ruleId,
      settingOptionsQuery.current?.defaultGlucoseFreshnessMinutes
    );
  }

  // Switching smart snooze on adds no condition. With none, the engine extends only a high or
  // low alert, and only while glucose moves back toward range; a seeded condition would replace
  // that with one the person did not choose.
  function toggleSmartSnooze(checked: boolean): void {
    editor.clientConfig.snooze.smartSnooze = checked;
  }

  function addSnoozeConditions(): void {
    editor.clientConfig.snooze.conditions = [
      {
        type: "composite",
        _uid: crypto.randomUUID(),
        composite: { operator: "and", conditions: [] },
      },
    ];
  }

  /** All that the history check asks about but the name, so it runs again when that changes. */
  const historyKey = $derived(JSON.stringify({ ...buildReplayRule(), name: undefined }));
</script>

<svelte:head>
  <title>{editor.name || "Alert"} · Nocturne</title>
</svelte:head>

{#snippet heading()}
  <Button
    type="button"
    variant="ghost"
    size="icon"
    onclick={() => goto(resolve("alerts"))}
    aria-label="Back to alerts"
  >
    <ArrowLeft class="h-4 w-4" />
  </Button>
  <div class="min-w-0">
    <h1 class="text-2xl font-bold truncate">
      {editor.name || "Alert"}
    </h1>
    <p class="text-sm text-muted-foreground">{canChange ? "Edit alert" : "View alert"}</p>
  </div>
{/snippet}

<div class="@container container mx-auto p-3 @md:p-6 max-w-7xl {canChange ? 'max-md:pb-24' : ''}">
  <!-- Header -->
  {#if canChange}
    <EditorActionBar>
      {#snippet leading()}
        {@render heading()}
      {/snippet}
      {#snippet actions()}
        <Button
          type="button"
          variant="outline"
          size="sm"
          onclick={() => (confirmingDelete = true)}
          disabled={deleting}
        >
          {#if deleting}
            <Loader2 class="h-4 w-4 mr-2 animate-spin" />
          {:else}
            <Trash2 class="h-4 w-4 mr-2" />
          {/if}
          Delete
        </Button>
        <Button
          type="button"
          onclick={requestSave}
          disabled={saving || keeping || loading || !canSave}
          aria-describedby={saveBlocked ? "rule-save-blocked" : undefined}
        >
          {#if saving}
            <Loader2 class="h-4 w-4 mr-2 animate-spin" />
          {:else}
            <Save class="h-4 w-4 mr-2" />
          {/if}
          Save
        </Button>
      {/snippet}
    </EditorActionBar>
  {:else}
    <div class="mb-6 flex min-w-0 items-center gap-2">
      {@render heading()}
    </div>
    <p
      id="rule-read-only"
      class="mb-4 rounded-md border p-3 text-sm text-muted-foreground"
      data-testid="rule-read-only"
    >
      You can see this alert but you cannot change it. Changing it needs the alerts.readwrite
      permission.
    </p>
  {/if}

  {#if error}
    <div
      class="mb-4 rounded-md border border-destructive/40 bg-destructive/5 p-3 text-sm text-destructive"
      role="alert"
    >
      {error}
      {#if changedElsewhere}
        <Button variant="outline" size="sm" class="mt-2 block" onclick={loadAgain}>
          Load alert again
        </Button>
      {/if}
    </div>
  {/if}

  {#if review || saveBlocked}
    <section
      class="mb-4 flex items-start gap-3 rounded-lg border px-4 py-3 {severity('warning', 'strip')}"
      aria-labelledby="rule-review-heading"
      data-testid="rule-review"
    >
      <TriangleAlert class="mt-0.5 h-4 w-4 shrink-0" aria-hidden="true" />
      <div class="min-w-0 text-sm">
        <h2 id="rule-review-heading" class="font-medium">Needs review</h2>
        {#if review}<p>{review}</p>{/if}
        {#if saveBlocked}
          <p id="rule-save-blocked" class="mt-1">{partsToChangeMessage(unchangedParts)}</p>
        {/if}
      </div>
    </section>
  {/if}

  {#if ruleQuery.current?.hold}
    {@const hold = ruleQuery.current.hold}
    <div
      class="mb-4 flex items-start gap-2 rounded-md border p-3 text-sm text-status-warning"
      data-testid="rule-hold"
    >
      <Hourglass class="mt-0.5 h-4 w-4 shrink-0" aria-hidden="true" />
      <div>
        <p>
          {holdSinceText(hold)} This rule cannot open an alert until usable data comes back. After
          24 hours with no usable data, Nocturne closes an open alert.
        </p>
        {#each holdFactLines(hold) as line (line)}
          <p>{line}</p>
        {/each}
      </div>
    </div>
  {/if}

  {#if ruleQuery.current?.heldBackBy?.length}
    <div
      class="mb-4 flex items-start gap-2 rounded-md border p-3 text-sm"
      data-testid="rule-held-back"
    >
      <Hand class="mt-0.5 h-4 w-4 shrink-0" aria-hidden="true" />
      <div>
        {#each ruleQuery.current.heldBackBy as holdBack (holdBack.alertRuleId)}
          <p>{heldBackText(holdBack)}</p>
        {/each}
        <p class="text-muted-foreground">
          The condition of this rule would be true if it did not wait for another alert.
        </p>
      </div>
    </div>
  {/if}

  {#if ruleQuery.current?.leftOnByMutes?.length}
    <div class="mb-4 space-y-1 text-sm text-muted-foreground" data-testid="rule-left-on-by-mutes">
      {#each ruleQuery.current.leftOnByMutes as mute (mute)}
        {#if mute === DndScope.Lows}
          <p>A mute of lows does not silence this rule.</p>
        {:else if mute === DndScope.Highs}
          <p>A mute of highs does not silence this rule.</p>
        {/if}
      {/each}
    </div>
  {/if}

  {#if readStates.length > 0}
    <OpenStates reads={readStates} />
  {/if}

  <div class="grid grid-cols-1 gap-6 @3xl:grid-cols-[minmax(0,1fr)_320px] @3xl:items-start">
    <!-- Main editor column. The fieldset disables every control in it natively; a select, a menu and
         a drag start on pointer events, which a disabled control can still get, so those are off too.
         Links stay usable. -->
    <fieldset
      disabled={!canChange}
      aria-describedby={canChange ? undefined : "rule-read-only"}
      class="min-w-0 space-y-6 disabled:pointer-events-none disabled:[&_a]:pointer-events-auto"
      data-testid="alert-rule-fields"
    >
      {#if loading}
        <Card>
          <CardHeader>
            <Skeleton class="h-5 w-40" />
          </CardHeader>
          <CardContent class="space-y-3">
            <Skeleton class="h-9 w-full" />
            <Skeleton class="h-20 w-full" />
          </CardContent>
        </Card>
      {:else}
        <!-- Identity -->
        <Card data-testid="alert-identity-card">
          <CardHeader class="flex flex-row items-start justify-between gap-4">
            <div class="space-y-1.5">
              <CardTitle>Name and severity</CardTitle>
              <CardDescription>The notification shows the name.</CardDescription>
            </div>
            <div class="flex items-center gap-2 shrink-0">
              <Label class="cursor-pointer" for="rule-enabled">Enabled</Label>
              <Switch
                id="rule-enabled"
                data-testid="alert-enabled"
                checked={editor.isEnabled}
                onCheckedChange={(c: boolean) => {
                  editor.isEnabled = c;
                }}
              />
            </div>
          </CardHeader>
          <CardContent class="space-y-4">
            <div class="space-y-2">
              <Label for="rule-name">Name</Label>
              <Input
                id="rule-name"
                type="text"
                placeholder="Approaching low"
                value={editor.name}
                oninput={(e: Event & { currentTarget: HTMLInputElement }) => {
                  editor.name = e.currentTarget.value;
                }}
              />
            </div>
            <div class="space-y-2">
              <Label for="rule-desc">Description (optional)</Label>
              <Textarea
                id="rule-desc"
                rows={2}
                placeholder="A note for yourself about this alert"
                value={editor.description}
                oninput={(e: Event & { currentTarget: HTMLTextAreaElement }) => {
                  editor.description = e.currentTarget.value;
                }}
              />
            </div>
            <div class="space-y-2">
              <Label for="rule-severity">Severity</Label>
              <Select.Root
                type="single"
                value={editor.severity}
                onValueChange={(v) => {
                  const parsed = severitySchema.safeParse(v);
                  if (parsed.success) editor.severity = parsed.data;
                }}
              >
                <Select.Trigger id="rule-severity" data-testid="alert-severity">
                  {severityLabel(editor.severity)}
                </Select.Trigger>
                <Select.Content>
                  {#each severityOptions as o (o.value)}
                    <Select.Item value={o.value} label={o.label} />
                  {/each}
                </Select.Content>
              </Select.Root>
              <p class="text-sm text-muted-foreground">{severityDescription(editor.severity)}</p>
            </div>
            {#if editor.severity !== AlertRuleSeverity.Critical}
              <div class="flex items-center gap-2" data-testid="alert-allow-dnd">
                <Checkbox
                  id="rule-allow-dnd"
                  checked={editor.allowThroughDnd}
                  onCheckedChange={(c: boolean) => {
                    editor.allowThroughDnd = c === true;
                  }}
                />
                <Label class="cursor-pointer" for="rule-allow-dnd">
                  Also alert during Do Not Disturb
                </Label>
              </div>
            {/if}
          </CardContent>
        </Card>

        <!-- Condition tree -->
        <Card data-testid="alert-condition-card">
          <CardHeader>
            <CardTitle>Condition</CardTitle>
            <CardDescription>The alert starts when these conditions are true.</CardDescription>
          </CardHeader>
          <CardContent>
            {#if editor.condition}
              <RuleBuilder
                bind:node={editor.condition}
                {availableRules}
                alertsThroughDnd={passesDnd(editor)}
              />
            {/if}
          </CardContent>
        </Card>

        <!-- Channels -->
        <Card data-testid="alert-channels-card">
          <CardHeader>
            <CardTitle>Channels</CardTitle>
            <CardDescription>
              Where the alert goes. It goes to each channel at the same time.
            </CardDescription>
          </CardHeader>
          <CardContent class="space-y-3">
            <ChannelsSection
              bind:channels={editor.channels}
              severity={editor.severity}
              condition={editor.condition}
              renotify={editor.renotify}
              onKeep={keepStopped}
              busy={saving || keeping}
            />
            <OpenOnlyWarning channels={editor.channels} canEdit={canChange} />
          </CardContent>
        </Card>

        <Card data-testid="alert-repeat-card">
          <CardHeader>
            <CardTitle>Repeat</CardTitle>
            <CardDescription>
              Send the alert again while it is active and no one acknowledges it, and make it
              stronger as it continues.
            </CardDescription>
          </CardHeader>
          <CardContent>
            <RepeatSection
              bind:renotify={editor.renotify}
              bind:channels={editor.channels}
              options={settingOptionsQuery.current}
              {intervalRefusal}
              canEdit={canChange}
            />
          </CardContent>
        </Card>

        <Card data-testid="alert-supersedes-card">
          <CardHeader>
            <CardTitle>Alerts this alert replaces</CardTitle>
            <CardDescription>
              While this alert is active, the alerts you select stay in the list but send nothing.
              When this alert stops, an alert that is still active sends again. If no channel of
              this alert works, it does not silence the others.
            </CardDescription>
          </CardHeader>
          <CardContent>
            <SupersedesSection
              bind:supersedes={editor.supersedes}
              rules={otherRules}
              channels={editor.channels}
              severity={editor.severity}
              blocked={ruleQuery.current?.cannotSupersede ?? []}
            />
          </CardContent>
        </Card>

        <!-- Auto-resolve -->
        <Card data-testid="alert-auto-resolve-card">
          <CardHeader>
            <CardTitle>Auto-resolve</CardTitle>
          </CardHeader>
          <CardContent>
            <AutoResolveSection
              bind:enabled={editor.autoResolveEnabled}
              bind:condition={editor.autoResolveCondition}
              firingCondition={editor.condition}
              {availableRules}
              canEdit={canChange}
            />
          </CardContent>
        </Card>

        <!-- Advanced -->
        <Card data-testid="alert-advanced-card">
          <CardContent class="pt-6">
            <AdvancedSection bind:editor canEdit={canChange} />
          </CardContent>
        </Card>

        <!-- Smart snooze -->
        <Card data-testid="alert-smart-snooze-card">
          <CardHeader>
            <CardTitle>Smart snooze</CardTitle>
            <CardDescription>
              When you snooze this alert, Nocturne can extend the snooze for you. Each extension
              counts toward the snooze limit of the alert. If there is no recent glucose reading,
              the alert starts again.
            </CardDescription>
          </CardHeader>
          <CardContent class="space-y-4">
            <div class="flex items-center justify-between gap-2">
              <Label class="cursor-pointer" for="smart-snooze">Enable smart snooze</Label>
              <Switch
                id="smart-snooze"
                checked={smartSnoozeOn}
                onCheckedChange={toggleSmartSnooze}
              />
            </div>
            {#if smartSnoozeOn}
              <div class="space-y-2">
                <Label for="smart-snooze-min">Extend by (minutes)</Label>
                <ConditionNumberInput
                  id="smart-snooze-min"
                  min={1}
                  size="default"
                  class="max-w-32"
                  value={smartSnoozeMinutes}
                  onChange={(entered) =>
                    (editor.clientConfig.snooze.smartSnoozeExtendMinutes = entered)
                  }
                />
              </div>
              {#if editor.clientConfig.snooze.conditions.length > 0}
                <div class="space-y-2">
                  {#each editor.clientConfig.snooze.conditions as _c, i (i)}
                    <RuleBuilder
                      bind:node={editor.clientConfig.snooze.conditions[i]}
                      {availableRules}
                      purpose="snooze"
                    />
                  {/each}
                </div>
                <p class="text-sm text-muted-foreground">
                  With no conditions in this list, Nocturne extends only high and low glucose
                  alerts, and only while glucose moves back toward range.
                </p>
              {:else}
                <p class="text-sm text-muted-foreground" data-testid="smart-snooze-default">
                  Nocturne extends the snooze of a high or low glucose alert only while glucose
                  moves back toward range. The snooze of every other alert ends at its set time.
                </p>
                <Button type="button" variant="outline" size="sm" onclick={addSnoozeConditions}>
                  Set your own conditions
                </Button>
              {/if}
            {/if}
          </CardContent>
        </Card>
      {/if}
    </fieldset>

    <!-- Right rail: test alert + historic firings -->
    <aside
      class="min-w-0 @3xl:sticky @3xl:top-[calc(var(--app-sticky-top,0px)_+_var(--editor-bar-height,0px)_+_1.5rem)] self-start space-y-4"
    >
      <Card>
        <CardHeader>
          <CardTitle class="text-base">Check the alert</CardTitle>
        </CardHeader>
        <CardContent class="space-y-3">
          {#if !loading && editor.condition && !freshnessIssue(editor, settingOptionsQuery.current)}
            <HistoryCheck
              compact
              rule={buildReplayRule}
              condition={editor.condition}
              severity={editor.severity}
              watch={historyKey}
              onOpenReplay={openReplay}
            />
          {/if}
          {#if canChange}
            <Button
              type="button"
              variant="outline"
              class="w-full justify-start"
              onclick={fireSaved}
              disabled={testingSaved || loading}
            >
              {#if testingSaved}
                <Loader2 class="h-4 w-4 mr-2 animate-spin" />
              {:else}
                <Send class="h-4 w-4 mr-2" />
              {/if}
              Send a test alert
            </Button>
            {#if testSent && testNotSent.length > 0}
              <ChannelsNotSent messages={testNotSent} />
            {:else if testSent}
              <p class="flex items-center gap-1.5 text-sm text-success" role="status">
                <Check class="size-4" aria-hidden="true" />
                Test alert sent. Make sure that it arrived.
              </p>
            {:else if isDirty && !loading}
              <p class="text-sm text-muted-foreground">
                The test uses the saved alert. Save your changes first to test them.
              </p>
            {/if}
          {/if}
          <Button
            type="button"
            variant="outline"
            class="w-full justify-start"
            onclick={() => openReplay()}
            disabled={loading}
          >
            <PlayCircle class="h-4 w-4 mr-2" />
            Replay a past day
          </Button>
        </CardContent>
      </Card>

      <Card>
        <CardHeader>
          <CardTitle class="text-base flex items-center gap-2">
            <HistoryIcon class="h-4 w-4" /> Past alerts
          </CardTitle>
          <CardDescription size="sm">
            The times this alert started. Select one to replay that day.
          </CardDescription>
        </CardHeader>
        <CardContent class="space-y-1.5">
          {#if historyQuery.current === undefined && historyQuery.error}
            <ReadFailed
              compact
              message="Could not load the past alerts. Reload the page to try again."
            />
          {:else if historyQuery.current === undefined}
            <ReadPending />
          {:else if history.length === 0}
            <EmptyState
              art="clock"
              size="compact"
              variant="outline"
              title="This alert has not started yet"
            />
          {:else}
            <div class="max-h-72 overflow-y-auto space-y-1">
              {#each history as h (h.id)}
                <div class="rounded-md border bg-background">
                  <div class="flex items-center gap-1 rounded-md pr-1 hover:bg-muted">
                    <Button
                      variant="ghost"
                      size="xs"
                      class="flex min-w-0 flex-1 items-center text-left"
                      onclick={() => openReplay(h.startedAt)}
                      title="Replay this day"
                    >
                      <span
                        class="h-1.5 w-1.5 shrink-0 rounded-full color-key {severity(
                          h.severity,
                          'dot'
                        )}"
                        aria-hidden="true"
                      ></span>
                      <span class="min-w-0 flex-1 truncate tabular-nums">
                        {formatHistoryRow(h.startedAt)}
                      </span>
                      {#if h.acknowledgedAt}
                        <Check class="size-3 shrink-0 text-muted-foreground" aria-hidden="true" />
                        <span class="sr-only">Acknowledged</span>
                      {/if}
                    </Button>
                    {#if h.startedAt && reviewHref}
                      <Button
                        variant="ghost-muted"
                        size="icon-xs"
                        class="shrink-0"
                        href={reviewHref(new Date(h.startedAt))}
                        title="Open day in review"
                        aria-label="Open day in review"
                      >
                        <CalendarDays class="h-3.5 w-3.5" />
                      </Button>
                    {/if}
                  </div>
                  <AlertMetBy points={h.metBy} class="px-2 pb-1.5 text-muted-foreground" />
                  <AlertTimeline
                    timeline={h.timeline}
                    startedAt={h.startedAt}
                    endedAt={h.endedAt}
                    class="px-2 pb-1.5"
                  />
                  <AlertFallbacks
                    fallbacks={h.fallbacks}
                    startedAt={h.startedAt}
                    endedAt={h.endedAt}
                    class="px-2 pb-1.5"
                  />
                </div>
              {/each}
            </div>
          {/if}
        </CardContent>
      </Card>
    </aside>
  </div>
</div>

<ConfirmDialog
  bind:open={confirmingDisable}
  title={`Disable "${editor.name}"?`}
  confirmLabel="Disable"
  destructive
  busy={saving}
  onConfirm={save}
>
  {#snippet description()}
    {lastLowCoverMessage()}
  {/snippet}
</ConfirmDialog>

<ConfirmDialog
  bind:open={confirmingDelete}
  title={`Delete "${editor.name}"?`}
  confirmLabel="Delete"
  busy={deleting}
  onConfirm={destroy}
>
  {#snippet description()}
    {#if lastLowCover}
      {lastLowCoverMessage()}
    {/if}
    This rule will stop firing immediately. Existing alert history is preserved. This action cannot
    be undone.
  {/snippet}
</ConfirmDialog>

<Dialog.Root bind:open={replayOpen}>
  <!-- eslint-disable shadcn/no-restyle -- the replay workbench fills the viewport; its bordered header and scrolling body pad themselves, so the dialog cannot -->
  <Dialog.Content
    class="flex h-[90vh] max-h-[90vh] w-[calc(100vw-1rem)] max-w-6xl flex-col gap-0 overflow-hidden p-0 sm:w-[95vw] sm:max-w-7xl"
  >
    <Dialog.Header class="border-b px-4 py-3">
      <Dialog.Title class="flex items-center gap-2">
        <PlayCircle class="h-4 w-4" /> Replay
      </Dialog.Title>
      <Dialog.Description>
        This alert and your other alerts, played against the glucose of that day. Nothing is sent.
      </Dialog.Description>
    </Dialog.Header>

    <div class="@container min-h-0 flex-1 overflow-hidden p-3 @md:p-4">
      <ReplayPanel
        initialCustomDate={replayInitialDate}
        rule={buildReplayRule}
        editingRuleId={ruleId}
        editingTree={editor.condition ?? undefined}
        availableRules={rulesQuery.current ?? []}
      />
    </div>
  </Dialog.Content>
  <!-- eslint-enable shadcn/no-restyle -->
</Dialog.Root>

<UnsavedGuard dirty={!loading && !deleting && isDirty} />
