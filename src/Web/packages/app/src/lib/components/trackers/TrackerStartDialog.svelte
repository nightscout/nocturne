<script lang="ts">
  import { timeDay } from "d3-time";
  import * as Dialog from "#lib/components/ui/dialog/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { TextareaAutosize } from "#lib/components/ui/textarea/index.js";
  import Play from "@lucide/svelte/icons/play";
  import { cn } from "#lib/utils/index.js";
  import { severityStyle } from "#lib/utils/severity-style.js";
  import { formatClock, formatShortDate, time } from "#lib/utils/formatting.js";
  import { useToastSubmission } from "#lib/forms/index.js";

  import {
    type TrackerDefinitionDto,
    type TrackerInstanceDto,
    type TrackerReplacementDto,
    TrackerCategory,
    TrackerMode,
    CompletionReason,
    type SiteRequest,
  } from "#lib/api/index.js";
  import { createSitePlacement } from "#lib/api/generated/sitePlacements.generated.remote.js";
  import { satisfiesScope } from "#lib/authorization/scopes.js";
  import { EnabledSiteKinds } from "#lib/components/sites/enabled-kinds.svelte.js";
  import { refreshSiteQueries } from "#lib/components/sites/refresh-site-queries.js";
  import SitePicker from "#lib/components/sites/SitePicker.svelte";
  import { page } from "$app/state";
  import { toast } from "svelte-sonner";
  import * as trackersRemote from "#lib/api/generated/trackers.generated.remote.js";
  import ReplacedReasonField from "./ReplacedReasonField.svelte";
  import { completionReasonLabel } from "./completion-reasons.svelte";
  import { hoursText, minutesText } from "#lib/utils/count-phrases.svelte.js";

  interface TrackerStartDialogProps {
    open: boolean;
    definition: TrackerDefinitionDto | null;
    history?: TrackerInstanceDto[];
    onClose: () => void;
    onStart?: () => void;
  }

  let {
    open = $bindable(false),
    definition,
    history = [],
    onClose,
    onStart,
  }: TrackerStartDialogProps = $props();

  let startNotes = $state("");
  let startedAtString = $state("");
  let scheduledAtString = $state("");
  const submission = useToastSubmission("Failed to start tracker");

  const siteKinds = new EnabledSiteKinds();
  let site = $state<SiteRequest | null>(null);
  const siteKind = $derived(
    satisfiesScope(page.data.effectivePermissions ?? [], "devices.readwrite")
      ? siteKinds.ofTracker(definition?.category)
      : undefined
  );

  // Derived mode check
  const isEventMode = $derived(definition?.mode === TrackerMode.Event);

  /** Kept while a changed start time is read, or its read fails, so a chosen reason is not lost. */
  let replacement = $state.raw<TrackerReplacementDto>();
  let chosenReason = $state<CompletionReason>();

  // Reset form when dialog opens
  $effect(() => {
    if (open) {
      startNotes = "";
      site = null;
      replacement = undefined;
      chosenReason = undefined;
      const now = new Date();
      const offset = now.getTimezoneOffset() * 60000;
      startedAtString = new Date(now.getTime() - offset).toISOString().slice(0, 16);
      // Default scheduled time to tomorrow at 9am for event mode
      const tomorrow = new Date(now.getFullYear(), now.getMonth(), now.getDate() + 1, 9);
      scheduledAtString = new Date(tomorrow.getTime() - offset).toISOString().slice(0, 16);
    }
  });

  const startedAt = $derived.by(() => {
    const at = new Date(startedAtString);
    return isNaN(at.getTime()) ? undefined : at.toISOString();
  });
  const replacementQuery = $derived(
    open && definition?.id && !isEventMode && startedAt
      ? trackersRemote.getReplacement({ id: definition.id, startedAt })
      : undefined
  );
  $effect(() => {
    if (replacementQuery?.loading || replacementQuery?.error) return;
    replacement = replacementQuery?.current;
  });

  const lastCompletion = $derived.by(() => {
    if (!definition?.id || history.length === 0) return null;
    const defId = definition.id;
    const historyForDef = history
      .filter((i) => i.definitionId === defId)
      .sort((a, b) => {
        const dateA = a.completedAt ? new Date(a.completedAt).getTime() : 0;
        const dateB = b.completedAt ? new Date(b.completedAt).getTime() : 0;
        return dateB - dateA;
      });
    return historyForDef.length > 0 ? historyForDef[0] : null;
  });

  function lastCompletedText(date: Date | string): string {
    const d = new Date(date);
    const now = new Date();

    const isSameDay = (a: Date, b: Date) =>
      a.getFullYear() === b.getFullYear() &&
      a.getMonth() === b.getMonth() &&
      a.getDate() === b.getDate();

    const yesterday = timeDay.offset(now, -1);

    const timeStr = time(d);

    if (isSameDay(d, now)) {
      return `Last completed today at ${timeStr}`;
    } else if (isSameDay(d, yesterday)) {
      return `Last completed yesterday at ${timeStr}`;
    } else {
      return `Last completed on ${formatShortDate(d)} at ${timeStr}`;
    }
  }

  function isDefaultReason(
    reason: CompletionReason | undefined,
    category: TrackerCategory
  ): boolean {
    if (!reason) return true;
    switch (category) {
      case TrackerCategory.Reservoir:
        return reason === CompletionReason.Refilled;
      case TrackerCategory.Appointment:
        return reason === CompletionReason.Attended;
      default:
        return reason === CompletionReason.Completed;
    }
  }

  const startPreview = $derived.by(() => {
    if (!definition || !definition.notificationThresholds) return [];

    const now = new Date();
    let referenceTime: Date;

    if (isEventMode) {
      if (!scheduledAtString) return [];
      referenceTime = new Date(scheduledAtString);
    } else {
      if (!startedAtString) return [];
      referenceTime = new Date(startedAtString);
    }

    if (isNaN(referenceTime.getTime())) return [];

    return definition.notificationThresholds
      .filter((n) => n.offsetMinutes !== undefined && n.offsetMinutes !== null)
      .map((n) => {
        const triggerTime = new Date(referenceTime.getTime() + n.offsetMinutes! * 60 * 1000);
        const timeUntil = triggerTime.getTime() - now.getTime();
        const hoursUntil = timeUntil / (1000 * 60 * 60);

        return {
          ...n,
          triggerTime,
          isPast: timeUntil < 0,
          relativeTime:
            Math.abs(hoursUntil) < 1
              ? minutesText(Math.abs(Math.round(hoursUntil * 60)))
              : hoursText(Number(Math.abs(hoursUntil).toFixed(1))),
        };
      })
      .sort((a, b) => a.triggerTime.getTime() - b.triggerTime.getTime());
  });

  async function handleStart() {
    if (!definition?.id) return;
    const defId = definition.id;
    const replacedId = replacement?.run?.id;
    const scheduledAt = scheduledAtString ? new Date(scheduledAtString) : undefined;

    await submission.run(async () => {
      const started = await trackersRemote.startInstance({
        definitionId: defId,
        startNotes: startNotes || undefined,
        startedAt: isEventMode ? undefined : startedAt,
        scheduledAt: isEventMode
          ? scheduledAt
            ? scheduledAt.toISOString()
            : undefined
          : undefined,
        replacedRun:
          replacedId && chosenReason ? { instanceId: replacedId, reason: chosenReason } : undefined,
      });

      if (siteKind && !isEventMode && site?.zone && started?.id) {
        try {
          await createSitePlacement({ ...site, kind: siteKind, trackerInstanceId: started.id });
          await refreshSiteQueries(siteKind);
        } catch {
          // The tracker runs, so a second try of the whole form would start another one.
          toast.error("The tracker started, but the place was not saved. Add it on Body sites.");
        }
      }

      open = false;
      onStart?.();
    });
  }

  function handleClose() {
    open = false;
    onClose();
  }
</script>

<Dialog.Root bind:open>
  <Dialog.Content class="max-h-[90vh] overflow-y-auto sm:max-w-[425px]">
    <Dialog.Header>
      <Dialog.Title>Start {definition?.name ?? "Tracker"}</Dialog.Title>
      <Dialog.Description>
        {#if lastCompletion}
          {@const reason = lastCompletion.completionReason}
          {@const category = definition?.category ?? TrackerCategory.Consumable}
          <div class="flex flex-col gap-1 mt-1">
            <span class="text-xs text-muted-foreground">
              {lastCompletedText((lastCompletion.completedAt ?? lastCompletion.startedAt)!)}
              {#if !isDefaultReason(reason, category)}
                ({completionReasonLabel(reason ?? CompletionReason.Completed)})
              {/if}
            </span>
          </div>
        {:else if definition?.name}
          Begin tracking {definition.name}.
        {:else}
          Begin tracking.
        {/if}
      </Dialog.Description>
    </Dialog.Header>
    <div class="grid gap-4 py-4">
      {#if isEventMode}
        <div class="space-y-2">
          <Label for="scheduledAt">Scheduled for</Label>
          <Input type="datetime-local" id="scheduledAt" bind:value={scheduledAtString} />
          <p class="text-2xs text-muted-foreground">When is this event scheduled?</p>
        </div>
      {:else}
        <div class="space-y-2">
          <Label for="startedAt">Start time</Label>
          <Input type="datetime-local" id="startedAt" bind:value={startedAtString} />
          <p class="text-2xs text-muted-foreground">Adjust if you started this earlier.</p>
        </div>
      {/if}

      {#if replacement?.run && replacement.reason}
        <ReplacedReasonField
          run={replacement.run}
          inferred={replacement.reason}
          bind:chosen={chosenReason}
        />
      {:else if replacementQuery?.error}
        <p class="text-2xs text-muted-foreground">
          Nocturne could not check for a running tracker. If one is running, this start completes
          it.
        </p>
      {/if}

      {#if siteKind && !isEventMode}
        <SitePicker kind={siteKind} bind:value={site} />
      {/if}

      <div class="space-y-2">
        <Label for="startNotes">Notes (optional)</Label>
        <TextareaAutosize
          bind:value={startNotes}
          placeholder={
            isEventMode ? "For example, Dr. Smith, Room 204" : "For example, left arm, lot #12345"
          }
        />
      </div>

      {#if startPreview.length > 0}
        <div class="rounded-lg border bg-muted/50 p-3 mt-2">
          <Label size="sm" class="mb-2 block">Notification schedule (adjusted)</Label>
          <div class="space-y-2">
            {#each startPreview as preview, i (i)}
              {@const isPast = preview.isPast}
              <div class="flex items-center justify-between text-xs">
                <div class="flex items-center gap-2">
                  <div
                    class={cn(
                      "w-2 h-2 rounded-full color-key",
                      severityStyle(preview.urgency).fill
                    )}
                  ></div>
                  <span>{preview.hours}h</span>
                </div>
                <div
                  class={cn(
                    "flex flex-col items-end",
                    isPast ? "text-destructive" : "text-muted-foreground"
                  )}
                >
                  <span>
                    {isPast ? "Triggered" : "Triggering in"}
                    {preview.relativeTime}
                  </span>
                  <span class="text-2xs opacity-70">
                    {formatClock(preview.triggerTime, { seconds: true })}
                  </span>
                </div>
              </div>
            {/each}
          </div>
        </div>
      {/if}
    </div>
    <Dialog.Footer>
      <Button variant="outline" onclick={handleClose} disabled={submission.busy}>Cancel</Button>
      <Button onclick={handleStart} disabled={submission.busy || replacementQuery?.loading}>
        <Play class="h-4 w-4 mr-2" />
        {isEventMode ? "Schedule" : "Start"}
      </Button>
    </Dialog.Footer>
  </Dialog.Content>
</Dialog.Root>
