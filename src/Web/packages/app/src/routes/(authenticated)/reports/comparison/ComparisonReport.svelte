<script lang="ts">
  import { enumValue } from "#lib/components/ui/enum-value.js";
  import ArrowLeft from "@lucide/svelte/icons/arrow-left";
  import ArrowLeftRight from "@lucide/svelte/icons/arrow-left-right";
  import ArrowRight from "@lucide/svelte/icons/arrow-right";
  import CalendarDays from "@lucide/svelte/icons/calendar-days";
  import * as Card from "#lib/components/ui/card/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import * as Popover from "#lib/components/ui/popover/index.js";
  import * as Select from "#lib/components/ui/select/index.js";
  import GlucoseRangeCalendarPicker from "#lib/components/alerts/GlucoseRangeCalendarPicker.svelte";
  import TemplateChart from "#lib/components/reports/TemplateChart.svelte";
  import ExcludedTimeNotice from "#lib/components/reports/ExcludedTimeNotice.svelte";
  import BasalScheduleNote from "#lib/components/reports/BasalScheduleNote.svelte";
  import AidSetupComparison from "#lib/components/aid-setup/AidSetupComparison.svelte";
  import TimeZoneNote from "#lib/components/reports/TimeZoneNote.svelte";
  import { openAsCustomQuery } from "#lib/components/reports/custom/workspace/open-as-custom.js";
  import { useReportMenuLinks } from "#lib/hooks/report-slots.svelte.js";
  import LayoutDashboard from "@lucide/svelte/icons/layout-dashboard";
  import { setReportPrintMeta } from "#lib/components/reports/print/report-print.svelte.js";
  import { getV4ApiLimits } from "#lib/api/generated/metadatas.generated.remote.js";
  import { TimeZoneUnavailableReason } from "#lib/api/index.js";
  import { canOpenReport, reportViewer } from "#lib/navigation/report-navigation.svelte.js";
  import { formatShortDate } from "#lib/utils/formatting.js";
  import type { ReportResult } from "@nocturne/charts/core";
  import { page } from "$app/state";
  import { resolve } from "$app/paths";
  import { parseDate } from "@internationalized/date";
  import { untrack } from "svelte";
  import { useSearchParams } from "runed/kit";
  import { z } from "zod";
  import { reportInstants } from "#lib/reports/report-day.js";
  import { dayCount, dayPart, isDayString, startOfDay } from "#lib/utils/date-range.js";

  let { today }: { today: string } = $props();

  const PRESETS = [
    "last7-prior7",
    "last14-prior14",
    "last30-prior30",
    "thisMonth-lastMonth",
    "custom",
  ] as const;

  type Preset = (typeof PRESETS)[number];
  type Side = "a" | "b";

  type Periods = {
    a: { label: string; from: string; to: string };
    b: { label: string; from: string; to: string };
  };

  const DEFAULT_PRESET: Preset = "last14-prior14";

  /**
   * The comparison lives in the URL, so refresh, share and Back all reproduce it, and the committed
   * periods the queries read are the same values the labels and range lines render from —
   * previously the header read a draft the numbers had never been loaded for, so after Swap period
   * A's figures sat under period B's label until Load was pressed.
   */
  const ComparisonParamsSchema = z.object({
    preset: z.enum(PRESETS).nullable().default(null),
    aFrom: z.string().nullable().default(null),
    aTo: z.string().nullable().default(null),
    aLabel: z.string().nullable().default(null),
    bFrom: z.string().nullable().default(null),
    bTo: z.string().nullable().default(null),
    bLabel: z.string().nullable().default(null),
  });

  function shiftDays(day: string, days: number): string {
    return parseDate(day).add({ days }).toString();
  }

  function rangeDisplay(from: string, to: string): string {
    return `${formatShortDate(startOfDay(from), true)} – ${formatShortDate(startOfDay(to), true)}`;
  }

  function computePreset(preset: Preset): Periods {
    if (preset === "thisMonth-lastMonth") {
      const thisMonthStart = parseDate(today).set({ day: 1 });
      const lastMonthStart = thisMonthStart.subtract({ months: 1 });
      const lastMonthEnd = thisMonthStart.subtract({ days: 1 });
      return {
        a: {
          label: "Last month",
          from: lastMonthStart.toString(),
          to: lastMonthEnd.toString(),
        },
        b: { label: "This month", from: thisMonthStart.toString(), to: today },
      };
    }

    const span = preset === "last7-prior7" ? 7 : preset === "last14-prior14" ? 14 : 30;
    const bFrom = shiftDays(today, -(span - 1));
    const aTo = shiftDays(bFrom, -1);
    const aFrom = shiftDays(aTo, -(span - 1));
    return {
      a: { label: `Prior ${span} days`, from: aFrom, to: aTo },
      b: { label: `Last ${span} days`, from: bFrom, to: today },
    };
  }

  const presetOptions: { value: Preset; label: string }[] = [
    { value: "last7-prior7", label: "Last 7 vs prior 7 days" },
    { value: "last14-prior14", label: "Last 14 vs prior 14 days" },
    { value: "last30-prior30", label: "Last 30 vs prior 30 days" },
    { value: "thisMonth-lastMonth", label: "This month vs last month" },
    { value: "custom", label: "Custom" },
  ];

  const urlParams = useSearchParams(ComparisonParamsSchema, {
    showDefaults: true,
    noScroll: true,
  });

  /**
   * The committed comparison, read out of the URL with the preset as fallback. A day that isn't
   * resolvable falls back to the preset's rather than being fed to the queries.
   */
  function readCommitted(): Periods {
    const preset = urlParams.preset ?? DEFAULT_PRESET;
    const fromPreset = computePreset(preset === "custom" ? DEFAULT_PRESET : preset);
    const day = (value: string | null, fallback: string) =>
      dayPart(isDayString(value) ? value : fallback);
    return {
      a: {
        label: urlParams.aLabel ?? fromPreset.a.label,
        from: day(urlParams.aFrom, fromPreset.a.from),
        to: day(urlParams.aTo, fromPreset.a.to),
      },
      b: {
        label: urlParams.bLabel ?? fromPreset.b.label,
        from: day(urlParams.bFrom, fromPreset.b.from),
        to: day(urlParams.bTo, fromPreset.b.to),
      },
    };
  }

  const committed = $derived.by(readCommitted);

  /** The instants of a period, with the name the member gave it or else its days. */
  const instantsOf = (period: Periods[Side]) => ({
    ...reportInstants(period),
    label: period.label.trim() || rangeDisplay(period.from, period.to),
  });
  const named = $derived({ a: instantsOf(committed.a), b: instantsOf(committed.b) });

  setReportPrintMeta(() => ({
    period: {
      label: `${committed.a.label} (${rangeDisplay(committed.a.from, committed.a.to)}) vs ${committed.b.label} (${rangeDisplay(committed.b.from, committed.b.to)})`,
    },
  }));

  let openPopover = $state<Side | null>(null);
  let preset = $state<Preset>(untrack(() => urlParams.preset ?? DEFAULT_PRESET));
  /** Pending edits to the compared ranges, applied to the URL by Load. */
  let draft = $state<Periods>(untrack(readCommitted));

  /** Write a comparison to the URL, which is what the queries read. */
  function commit(next: Periods, nextPreset: Preset) {
    draft = next;
    preset = nextPreset;
    urlParams.update({
      preset: nextPreset,
      aFrom: next.a.from,
      aTo: next.a.to,
      aLabel: next.a.label,
      bFrom: next.b.from,
      bTo: next.b.to,
      bLabel: next.b.label,
    });
  }

  function applyPreset(p: Preset) {
    if (p === "custom") {
      preset = p;
      return;
    }
    commit(computePreset(p), p);
  }

  /**
   * Swapping exchanges the two committed periods, so it applies straight away rather than waiting
   * for Load.
   */
  function swap() {
    commit({ a: committed.b, b: committed.a }, "custom");
  }

  /**
   * A name commits on its own, without Load, once the member leaves the field: the report names its
   * periods, so each keystroke would run it again.
   */
  function setLabel(side: Side, label: string) {
    draft = { ...draft, [side]: { ...draft[side], label } };
    urlParams.update(side === "a" ? { aLabel: label } : { bLabel: label });
  }

  /** The member's builder takes the periods compared here, and their names. */
  const canOpenAsCustom = $derived(canOpenReport("/reports/custom/new", reportViewer(page.data)));
  const openAsCustomHref = $derived(
    resolve("/(authenticated)/reports/custom/new") + openAsCustomQuery("comparison", {}, committed)
  );
  useReportMenuLinks(() =>
    canOpenAsCustom
      ? [{ label: "Open as custom report", href: openAsCustomHref, icon: LayoutDashboard }]
      : []
  );

  /** The run's reason for having no time zone, when it is one the note knows. */
  function timeZoneReason(reason: string | null | undefined): TimeZoneUnavailableReason | null {
    return enumValue(TimeZoneUnavailableReason, reason) ?? null;
  }

  /** The hours a period's basal leaves out, which every row of a figure with basal carries. */
  function basalHoursLeftOut(report: ReportResult, side: Side): number {
    const key = side === "a" ? "basalScheduleMissingHoursA" : "basalScheduleMissingHoursB";
    const hours = report.panels.flatMap((panel) => panel.rows).map((row) => row[key]);
    return hours.find((value) => typeof value === "number") ?? 0;
  }

  // Only the compared windows need reloading; labels are excluded.
  const isDirty = $derived(
    draft.a.from !== committed.a.from ||
      draft.a.to !== committed.a.to ||
      draft.b.from !== committed.b.from ||
      draft.b.to !== committed.b.to
  );

  const limits = getV4ApiLimits();

  const presetLabel = $derived(presetOptions.find((p) => p.value === preset)?.label ?? "Custom");

  const sideConfigs = [
    { side: "a" as const, color: "var(--muted-foreground)" },
    { side: "b" as const, color: "var(--glucose-in-range)" },
  ];
</script>

<div class="@container space-y-6">
  <ExcludedTimeNotice periods={[named.a, named.b]} />

  <!-- Period controls — pickers/toggles are print chaff; compared period
       labels + ranges remain visible in the diff strip and TIR cards below. -->
  <Card.Root class="print:hidden">
    <Card.Content class="space-y-4 p-4">
      <div class="flex flex-wrap items-end gap-3">
        <div class="min-w-[220px] flex-1">
          <label class="mb-1 block text-xs font-medium text-muted-foreground" for="cmp-preset">
            Preset
          </label>
          <Select.Root
            type="single"
            value={preset}
            onValueChange={(v) => {
              const next = PRESETS.find((p) => p === v);
              if (next) applyPreset(next);
            }}
          >
            <Select.Trigger id="cmp-preset" class="w-full">
              {presetLabel}
            </Select.Trigger>
            <Select.Content>
              {#each presetOptions as opt (opt.value)}
                <Select.Item value={opt.value} label={opt.label} />
              {/each}
            </Select.Content>
          </Select.Root>
        </div>

        <Button variant="outline" size="sm" onclick={swap}>
          <ArrowLeftRight class="h-4 w-4" />
          Swap
        </Button>
        <Button size="sm" disabled={!isDirty} onclick={() => commit(draft, preset)}>Load</Button>
      </div>

      <div class="grid gap-4 border-t border-border pt-4 @xl:grid-cols-2">
        {#each sideConfigs as cfg (cfg.side)}
          {@const p = draft[cfg.side]}
          <div>
            <div class="mb-2 flex items-center gap-2">
              <span
                class="inline-block h-2 w-2 rounded-full bg-(--dot) color-key"
                style:--dot={cfg.color}
              ></span>
              <Input
                value={p.label}
                onchange={(e: Event & { currentTarget: HTMLInputElement }) =>
                  setLabel(cfg.side, e.currentTarget.value)
                }
                size="sm"
                variant="title"
              />
              <span class="ml-auto text-xs text-muted-foreground tabular-nums">
                {dayCount(p.from, p.to)}d
              </span>
            </div>
            <Popover.Root
              open={openPopover === cfg.side}
              onOpenChange={(v) => (openPopover = v ? cfg.side : null)}
            >
              <Popover.Trigger>
                {#snippet child({ props }: { props: Record<string, unknown> })}
                  <Button {...props} variant="outline" size="sm" class="w-full justify-start">
                    <CalendarDays class="h-3.5 w-3.5 text-muted-foreground shrink-0" />
                    <span class="tabular-nums">
                      {rangeDisplay(p.from, p.to)}
                    </span>
                  </Button>
                {/snippet}
              </Popover.Trigger>
              <Popover.Content class="p-0 w-auto" align="start">
                <GlucoseRangeCalendarPicker
                  startDate={p.from}
                  endDate={p.to}
                  maxDate={today}
                  maxDays={limits.current?.maxDateSpanDays}
                  onRangeChange={(start, end) => {
                    preset = "custom";
                    draft = {
                      ...draft,
                      [cfg.side]: { ...p, from: start, to: end },
                    };
                    openPopover = null;
                  }}
                />
              </Popover.Content>
            </Popover.Root>
          </div>
        {/each}
      </div>
    </Card.Content>
  </Card.Root>

  <Card.Root>
    <Card.Content class="space-y-4 p-4 @md:p-6 print:space-y-2 print:p-4">
      <div class="flex flex-wrap items-center gap-3 border-b border-border pb-3 print:hidden">
        <span class="inline-flex items-center gap-2 text-sm font-medium">
          <span class="inline-block h-2 w-2 rounded-full bg-muted-foreground color-key"></span>
          {committed.a.label}
        </span>
        <span class="text-sm text-muted-foreground">vs</span>
        <span class="inline-flex items-center gap-2 text-sm font-medium">
          <span class="inline-block h-2 w-2 rounded-full bg-glucose-in-range color-key"></span>
          {committed.b.label}
        </span>
        <span class="ml-auto text-xs text-muted-foreground tabular-nums">
          {rangeDisplay(committed.a.from, committed.a.to)}
          <ArrowRight class="mx-1 inline h-3 w-3" />
          {rangeDisplay(committed.b.from, committed.b.to)}
        </span>
      </div>

      <TemplateChart template="comparison" panels={["comparison"]} periods={committed}>
        {#snippet children(report)}
          {@const reason = timeZoneReason(report.timeZoneUnavailableReason)}
          {#if reason}
            <p class="text-sm text-muted-foreground" data-testid="comparison-time-zone-note">
              <TimeZoneNote {reason}>
                The average daily risk range (ADRR) is not shown for either period, and days with
                data are counted on UTC days.
              </TimeZoneNote>
            </p>
          {/if}
          {#each sideConfigs as { side } (side)}
            {@const hours = basalHoursLeftOut(report, side)}
            {#if hours > 0}
              <div class="mt-2 text-xs" data-testid="comparison-basal-note-{side}">
                <span class="font-medium">{committed[side].label}</span>
                <BasalScheduleNote
                  hours={page.data.isShareHost ? 0 : hours}
                  withheldHours={page.data.isShareHost ? hours : 0}
                />
              </div>
            {/if}
          {/each}
        {/snippet}
      </TemplateChart>

      <div class="flex justify-between gap-2 text-xs text-muted-foreground">
        <span class="inline-flex items-center gap-1">
          <ArrowLeft class="h-3 w-3" aria-hidden="true" />
          Lower in {committed.b.label}
        </span>
        <span>No change</span>
        <span class="inline-flex items-center gap-1">
          Higher in {committed.b.label}
          <ArrowRight class="h-3 w-3" aria-hidden="true" />
        </span>
      </div>
    </Card.Content>
  </Card.Root>

  <AidSetupComparison a={named.a} b={named.b} />
</div>
