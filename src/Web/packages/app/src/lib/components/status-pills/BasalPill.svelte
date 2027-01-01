<script lang="ts">
  import { Now } from "#lib/hooks/now.svelte.js";
  import { serverTime } from "#lib/stores/server-clock.svelte.js";
  import {
    formatMediumDateTime,
    formatShortDate,
    relativeAge,
    time,
  } from "#lib/utils/formatting.js";
  import StatusPill from "./StatusPill.svelte";
  import type { BasalPillData, PillInfoItem } from "#lib/types/status-pills.js";
  import { plural } from "#lib/utils/plural.js";

  interface BasalPillProps {
    data: BasalPillData | null;
  }

  let { data }: BasalPillProps = $props();

  const now = new Now();

  const doseTime = (mills: number | undefined) =>
    mills != null && new Date(mills).toDateString() !== new Date(now.current).toDateString()
      ? `${formatShortDate(mills)}, ${time(mills)}`
      : time(mills);

  /** Build info items for the popover */
  const info = $derived.by((): PillInfoItem[] => {
    if (!data) return [];

    const items: PillInfoItem[] = [];

    if (data.injection) {
      items.push({ label: "Last dose", value: data.display });
      if (data.injection.insulinName) {
        items.push({ label: "Insulin", value: data.injection.insulinName });
      }
      items.push({
        label: "Dose time",
        value: doseTime(data.injection.mills),
      });
      if (data.injection.estimatedRate != null) {
        items.push({
          label: "Estimated rate",
          value: `${data.injection.estimatedRate} U/h`,
        });
      }
      return items;
    }

    // Current basal info
    items.push({
      label: "Current basal",
      value: data.display,
    });

    // Active profile
    if (data.activeProfile) {
      items.push({
        label: "Active profile",
        value: data.activeProfile,
      });
    }

    if (data.suspension) {
      if (data.suspension.startTime) {
        items.push({
          label: "Suspended since",
          value: formatMediumDateTime(data.suspension.startTime),
        });
      }
      if (data.scheduledBasal != null) {
        items.push({
          label: "Basal profile value",
          value: `${data.scheduledBasal.toFixed(3)} U/h`,
        });
      }
    }

    // Temp basal details
    if (data.tempBasal) {
      items.push({ label: "------------", value: "" });

      items.push({
        label: "Active temp basal",
        value: `${data.tempBasal.rate}U/h`,
      });

      if (data.tempBasal.startTime) {
        items.push({
          label: "Active temp basal start",
          value: formatMediumDateTime(data.tempBasal.startTime),
        });
      }

      if (data.tempBasal.duration != null) {
        items.push({
          label: "Active temp basal duration",
          value: plural(data.tempBasal.duration, ["# min", "# mins"]),
        });
      }

      if (data.tempBasal.remaining != null) {
        items.push({
          label: "Active temp basal remaining",
          value: plural(data.tempBasal.remaining, ["# min", "# mins"]),
        });
      }

      if (data.scheduledBasal != null) {
        items.push({
          label: "Basal profile value",
          value: `${data.scheduledBasal.toFixed(3)} U/h`,
        });
      }
    }

    return items;
  });

  const pillLabel = $derived.by(() => {
    if (data?.suspension) return "Suspended";
    return data?.tempBasal ? "Temp basal" : "Basal";
  });
  const display = $derived(
    data?.injection
      ? `${data.display} · ${relativeAge(data.injection.mills, { now: serverTime(now.current) })}`
      : (data?.display ?? "---U/h")
  );
</script>

<StatusPill value={display} label={pillLabel} {info} />
