<script lang="ts">
  import { LoopFailureKind } from "@nocturne/api-client";
  import { Now } from "#lib/hooks/now.svelte.js";
  import { serverTime } from "#lib/stores/server-clock.svelte.js";
  import { estimated } from "#lib/utils/shown-glucose.svelte.js";
  import StatusPill from "./StatusPill.svelte";
  import TriangleAlert from "@lucide/svelte/icons/triangle-alert";
  import { bgLabel, relativeAge, time, bgText } from "#lib/utils/formatting.js";
  import {
    LoopStatus,
    type LoopPillData,
    type PillInfoItem,
    type AlertLevel,
  } from "#lib/types/status-pills.js";
  import { plural } from "#lib/utils/plural.js";

  interface LoopPillProps {
    data: LoopPillData | null;
    /** "nightscout" reads as cgm-remote-monitor's loop pill: "Loop ↻" and "2m ago ↝ 5.6". */
    variant?: "default" | "nightscout";
  }

  let { data, variant = "default" }: LoopPillProps = $props();

  const clock = new Now();
  const now = $derived(serverTime(clock.current));

  /** Build info items for the popover */
  const info = $derived.by((): PillInfoItem[] => {
    if (!data) return [];

    const items: PillInfoItem[] = [];

    // Last enacted action
    const enacted = data.lastEnacted;
    if (enacted) {
      let lead: string | undefined;
      let value = "";
      if (enacted.bolusVolume) {
        lead = "Automatic bolus";
        if (enacted.type === "cancel") {
          // @wc-include
          value = `${enacted.bolusVolume}U (temp basal canceled)`;
        } else {
          value = `${enacted.bolusVolume}U`;
        }
      } else if (enacted.type === "cancel") {
        lead = "Temp basal canceled";
      } else if (enacted.rate != null) {
        lead = "Temp basal started";
        if (enacted.duration != null) {
          // @wc-include
          value = `${enacted.rate.toFixed(2)}U/h for ${plural(enacted.duration, ["# min", "# mins"])}`;
        } else {
          value = `${enacted.rate.toFixed(2)}U/h`;
        }
      }

      items.push({ label: relativeAge(enacted.time, { now }), lead, value });
      if (data.iob != null) items.push({ label: "IOB", value: `${data.iob.toFixed(2)}U` });
      if (data.cob != null) items.push({ label: "COB", value: `${Math.round(data.cob)}g` });
      if (data.eventualBG != null)
        items.push({ label: "Eventual BG", value: eventual(data.eventualBG) });
    }

    // Error information
    if (data.status === LoopStatus.Error) {
      let value = data.failureReason;
      if (!value && data.failure === LoopFailureKind.CommandNotReceived) {
        value = "The pump did not receive the command";
      }
      items.push({
        label: "Error",
        value: value ?? "No reason available",
        tone: "destructive",
      });
    }

    return items;
  });

  const statusWord = $derived.by((): string => {
    switch (data?.status) {
      case LoopStatus.Enacted:
        // @wc-include
        // @wc-context: loop-status
        return "enacted";
      case LoopStatus.Looping:
        // @wc-include
        // @wc-context: loop-status
        return "looping";
      case LoopStatus.Error:
        // @wc-include
        // @wc-context: loop-status
        return "error";
      default:
        // @wc-include
        // @wc-context: loop-status
        return "not recent";
    }
  });

  // The symbols lib/plugins/loop.js shows for each status; its warning sign is the TriangleAlert icon.
  const nightscoutSymbol = $derived.by((): string | null => {
    switch (data?.status) {
      case LoopStatus.Enacted:
        return "⌁";
      case LoopStatus.Looping:
        return "↻";
      case LoopStatus.Warning:
        return null;
      case LoopStatus.Error:
        return "x";
      default:
        return "?";
    }
  });

  const pillLabel = $derived(
    variant === "nightscout"
      ? [data?.loopName ?? "Loop", nightscoutSymbol].filter(Boolean).join(" ")
      : `${data?.loopName ?? "Loop"} · ${statusWord}`
  );

  const eventual = (mgdl: number) => estimated(bgText(mgdl), data?.eventualIsEstimate);

  /** Build display value with time and eventual BG */
  const display = $derived.by(() => {
    if (!data?.lastLoopTime) return null;

    if (variant === "nightscout") {
      const age = relativeAge(data.lastLoopTime, { now });
      return data.eventualBG != null ? `${age} ↝ ${eventual(data.eventualBG)}` : age;
    }

    const at = time(data.lastLoopTime);

    if (data.eventualBG != null) {
      return `${at} · eventual ${eventual(data.eventualBG)} ${bgLabel()}`;
    }

    return at;
  });

  const level = $derived<AlertLevel>(data?.level ?? "none");
  const isStale = $derived(!data?.lastLoopTime);
</script>

<StatusPill
  value={display ?? "---"}
  label={pillLabel}
  labelIcon={
    variant === "nightscout" && data?.status === LoopStatus.Warning ? TriangleAlert : undefined
  }
  {info}
  {level}
  {isStale}
/>
