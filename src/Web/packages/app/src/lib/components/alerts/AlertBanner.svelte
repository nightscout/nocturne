<script lang="ts">
  import { untrack } from "svelte";
  import { prefersReducedMotion } from "svelte/motion";
  import { Button } from "#lib/components/ui/button/index.js";
  import { IsMobile } from "#lib/hooks/is-mobile.svelte.js";
  import { plural } from "#lib/utils/plural.js";
  import { followAlertBar } from "./alert-bar.js";
  import AlertTriangle from "@lucide/svelte/icons/triangle-alert";
  import BellOff from "@lucide/svelte/icons/bell-off";
  import Check from "@lucide/svelte/icons/check";
  import Hourglass from "@lucide/svelte/icons/hourglass";
  import { heldOpenText, holdFactLines, holdSinceText } from "./holdText.svelte";
  import {
    formatDateTimeCompact,
    formatList,
    relativeAge,
    time,
    toDate,
  } from "#lib/utils/formatting.js";
  import { severity } from "./severity";
  import { severityLabel } from "./severityLabel.svelte";
  import { minutesText } from "#lib/utils/count-phrases.svelte.js";
  import { seenBy } from "./receipts.svelte.js";
  import { conditionLabel } from "./conditionLabel.svelte";
  import { createAlertActions, SNOOZE_MINUTES } from "./alert-actions.svelte";
  import type { ActiveExcursionResponse } from "#lib/api/index.js";

  // The one surface that lists open alerts. A row leaves when the server closes
  // the excursion, or when the caller acknowledges, mutes or marks it seen. It
  // has no close button: that hid a live alert while recording nothing
  // server-side and halting no escalation.
  const actions = createAlertActions();
  const visibleAlerts = $derived(actions.alerts.filter((a) => actions.isOutstanding(a)));

  interface Props {
    /** The bar is below a header that slides, and goes with it. */
    belowHeader?: boolean;
  }

  const { belowHeader = false }: Props = $props();

  const LEVEL: Record<string, number> = { critical: 0, warning: 1, info: 2 };
  const level = ({ severity }: ActiveExcursionResponse) => LEVEL[severity ?? ""] ?? 3;
  /** The alert that the closed bar shows: one that alarms first, then the highest, then the oldest. */
  const lead = $derived(
    visibleAlerts.toSorted(
      (a, b) =>
        Number(actions.isAlarming(b)) - Number(actions.isAlarming(a)) ||
        level(a) - level(b) ||
        (toDate(a.startedAt)?.getTime() ?? 0) - (toDate(b.startedAt)?.getTime() ?? 0)
    )[0]
  );

  const onPhone = new IsMobile();
  let start = $state<HTMLElement>();
  let bar = $state<HTMLElement>();
  $effect(() => {
    if (!start || !bar) return;
    const follower = followAlertBar({
      start,
      bar,
      phone: () => onPhone.current,
      slides: () => belowHeader && onPhone.current && !prefersReducedMotion.current,
    });
    $effect(() => {
      void onPhone.current;
      void lead?.id;
      untrack(follower.again);
    });
    return follower.stop;
  });

  /** Long enough to be spoken. After it the alert is on the page once, in its row. */
  const ANNOUNCED_MS = 10_000;
  const known: string[] = [];
  let announced = $state.raw<{ ids: string[]; text: string }>();
  $effect(() => {
    const ids = visibleAlerts.map((a) => a.id ?? "");
    if (untrack(() => announced)?.ids.some((id) => !ids.includes(id))) announced = undefined;
    // One that is quiet is heard when it starts to alarm, and none a second time after a snooze.
    const starts = visibleAlerts.filter(
      (a) => actions.isAlarming(a) && !known.includes(a.id ?? "")
    );
    known.push(...starts.map((a) => a.id ?? ""));
    // The full-screen alert speaks for itself.
    const spoken = starts.filter((a) => a.severity !== "critical");
    if (spoken.length === 0) return;
    announced = {
      ids: spoken.map((a) => a.id ?? ""),
      text: formatList(
        spoken.map((a) => `${severityLabel(a.severity)}: ${a.ruleName ?? "Alert"}`),
        "unit"
      ),
    };
  });
  $effect(() => {
    if (!announced) return;
    const timer = setTimeout(() => (announced = undefined), ANNOUNCED_MS);
    return () => clearTimeout(timer);
  });
</script>

<!-- Keyed, so that the same words for another alert are spoken again. -->
<span role="alert" class="sr-only print:hidden">
  {#key announced}<span>{announced?.text}</span>{/key}
</span>
{#if visibleAlerts.length > 0}
  <div bind:this={start} class="top-(--app-alert-top,0px)"></div>
  <div
    bind:this={bar}
    data-slot="alert-bar"
    class="group/bar @container sticky z-40 flex flex-col border-b bg-background data-closed:justify-end data-held:overflow-y-auto print:hidden"
    role="region"
    aria-label="Active alerts"
  >
    {#each visibleAlerts as alert (alert.id)}
      <!-- Coloured by the rule's own severity: styling every banner as
           destructive made an info rule indistinguishable from a critical low. -->
      <div
        data-alert={alert.id}
        data-lead={alert.id === lead?.id ? "" : undefined}
        class={[
          "container mx-auto flex flex-col gap-2 border-b px-4 py-2 max-w-7xl last:border-b-0 @xl:flex-row @xl:items-center @xl:gap-3 max-md:@xl:py-0.5",
          "group-data-closed/bar:min-h-12 group-data-closed/bar:flex-row group-data-closed/bar:flex-wrap group-data-closed/bar:items-center group-data-closed/bar:gap-x-3 group-data-closed/bar:gap-y-1 group-data-closed/bar:border-b-0 group-data-closed/bar:py-0.5 group-data-closed/bar:not-data-lead:hidden",
          severity(alert.severity, "strip"),
        ]}
      >
        <div
          class="flex min-w-0 items-start gap-2 group-data-closed/bar:grow group-data-closed/bar:shrink group-data-closed/bar:basis-32 group-data-closed/bar:items-center @xl:flex-1 @xl:items-center"
        >
          <AlertTriangle class="mt-0.5 h-4 w-4 shrink-0 group-data-closed/bar:mt-0 @xl:mt-0" />
          <div
            class="flex-1 min-w-0 group-data-closed/bar:flex group-data-closed/bar:flex-wrap group-data-closed/bar:items-center group-data-closed/bar:gap-x-2"
          >
            <!-- Named as well as coloured: colour alone is unavailable to a
                 screen reader and to anyone who can't distinguish these hues. -->
            <span class="text-2xs font-semibold uppercase tracking-wider">
              {severityLabel(alert.severity)}
            </span>
            <span
              class="text-sm font-medium text-foreground group-data-closed/bar:order-last group-data-closed/bar:line-clamp-2 group-data-closed/bar:basis-full"
              data-testid="alert-name"
            >
              {alert.ruleName ?? "Alert"}
            </span>
            {#if visibleAlerts.length > 1}
              <span
                class="hidden text-xs text-muted-foreground group-data-closed/bar:block"
                data-testid="more-alerts"
              >
                {plural(visibleAlerts.length - 1, ["# more alert", "# more alerts"])}
              </span>
            {/if}
            <span class="contents group-data-closed/bar:hidden">
              <span class="text-sm text-muted-foreground mx-2">
                {conditionLabel(alert.conditionType)}
              </span>
              <span
                class="text-xs text-muted-foreground"
                title={toDate(alert.startedAt) ? formatDateTimeCompact(alert.startedAt) : undefined}
              >
                {relativeAge(alert.startedAt, { fallback: "Unknown" })}
              </span>
            </span>
            {#if alert.snoozedUntil}
              <!-- Still listed: a snooze pauses notifications, it does not
                   acknowledge the alert. -->
              <span
                class="ml-2 inline-flex items-center gap-1 text-xs text-muted-foreground group-data-closed/bar:ml-0"
              >
                <BellOff class="h-3 w-3" />
                Snoozed until {time(alert.snoozedUntil)}
              </span>
            {/if}
            {#if alert.silencedAt}
              <span
                class="ml-2 inline-flex items-center gap-1 text-xs text-muted-foreground group-data-closed/bar:ml-0"
                data-testid="alert-silent"
              >
                <BellOff class="h-3 w-3" />
                Silent while a higher alert is active
              </span>
            {:else if alert.heldByDoNotDisturb && !alert.snoozedUntil}
              <span
                class="ml-2 inline-flex items-center gap-1 text-xs text-muted-foreground group-data-closed/bar:ml-0"
                data-testid="alert-held-by-dnd"
              >
                <BellOff class="h-3 w-3" />
                Held by Do Not Disturb
              </span>
            {/if}
            <span class="contents group-data-closed/bar:hidden">
              {#if actions.hasAccount && seenBy(alert.receipts)}
                <span class="ml-2 text-xs text-muted-foreground">
                  {seenBy(alert.receipts)}
                </span>
              {/if}
              {#if alert.hold}
                <div
                  class="mt-1 flex items-start gap-1 text-xs text-muted-foreground"
                  data-testid="alert-hold"
                >
                  <Hourglass class="mt-0.5 h-3 w-3 shrink-0" aria-hidden="true" />
                  <div>
                    <p>{holdSinceText(alert.hold)} {heldOpenText()}</p>
                    {#each holdFactLines(alert.hold) as line (line)}
                      <p>{line}</p>
                    {/each}
                  </div>
                </div>
              {/if}
            </span>
          </div>
        </div>
        <div
          class="flex flex-wrap items-center gap-1 text-foreground group-data-closed/bar:ml-auto group-data-closed/bar:shrink-0 @xl:shrink-0"
        >
          {#if !alert.snoozedUntil && actions.snoozableInstance(alert)}
            <span class="contents group-data-closed/bar:hidden">
              <span class="text-xs text-muted-foreground">Snooze</span>
              {#each SNOOZE_MINUTES as minutes (minutes)}
                <Button
                  variant="ghost"
                  size="xs"
                  onclick={() => actions.snooze(alert, minutes)}
                  disabled={actions.busyId === alert.id}
                  aria-label="Snooze for {minutesText(minutes)}"
                >
                  {minutes}m
                </Button>
              {/each}
            </span>
          {/if}
          <div class="ml-auto" data-answer>
            {#if !actions.hasAccount}
              <Button
                variant="outline"
                size={onPhone.current ? "sm" : "xs"}
                onclick={() => actions.seen(alert.id ?? "")}
                disabled={actions.busyId === alert.id}
              >
                <Check class="h-3 w-3" />
                Seen
              </Button>
            {:else}
              <Button
                variant="outline"
                size={onPhone.current ? "sm" : "xs"}
                onclick={() => actions.acknowledge(alert.id ?? "")}
                disabled={actions.busyId === alert.id}
              >
                {#if alert.acknowledgesForEveryone}
                  <Check class="h-3 w-3" />
                  Acknowledge
                {:else}
                  <BellOff class="h-3 w-3" />
                  Mute for me
                {/if}
              </Button>
            {/if}
          </div>
        </div>
      </div>
    {/each}
  </div>
{/if}

<style>
  /* A control that the page scrolls to does not stop under the bar. The glucose bar sets its own. */
  :global(:root:has([data-slot="alert-bar"])) {
    scroll-padding-top: var(--alert-scroll-padding, 0px);
  }

  /* The bar is on the screen already, so the page does not scroll when the focus goes into it. */
  :global([data-slot="alert-bar"][data-stuck] button) {
    scroll-margin-top: -100vh;
  }

  /* A chart's tooltip is at the end of the document, and one near the top would cover the button. */
  :global(body:has([data-slot="alert-bar"]) .lc-tooltip-root) {
    z-index: 20;
  }
</style>
