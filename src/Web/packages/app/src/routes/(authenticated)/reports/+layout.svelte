<script lang="ts">
  import { daysText } from "#lib/utils/count-phrases.svelte.js";
  import { Key } from "@nocturne/ui/keys";
  import { page } from "$app/state";
  import { formatMediumDateRange } from "#lib/utils/formatting.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { ReportsFilterSidebar } from "#lib/components/layout/index.js";
  import ResourceGuard from "#lib/components/reports/ResourceGuard.svelte";
  import ReportContent from "#lib/components/reports/ReportContent.svelte";
  import ReportPageSwitcher from "#lib/components/reports/ReportPageSwitcher.svelte";
  import { loopAnalysisHeaderMark } from "#lib/components/reports/loop-analysis/loop-analysis-tour.svelte.js";
  import { NotAvailable } from "#lib/components/shared/index.js";
  import { insulinAndCarbs } from "#lib/utils/access-text.svelte.js";
  import { readScopeName } from "#lib/constants/scope-labels.svelte.js";
  import HistoryLimitNotice from "#lib/components/layout/HistoryLimitNotice.svelte";
  import ExcludedTimeNotice from "#lib/components/reports/ExcludedTimeNotice.svelte";
  import { reportInstants } from "#lib/reports/report-day.js";
  import ReportPrintHeader from "#lib/components/reports/print/ReportPrintHeader.svelte";
  import ReportActionsMenu from "#lib/components/reports/ReportActionsMenu.svelte";
  import {
    createReportPrintContext,
    installPrintFitFallback,
    printReport,
  } from "#lib/components/reports/print/report-print.svelte.js";
  import {
    reportCategories,
    reportDescription,
    reportSubRouteTitle,
    reportTitle,
    withheldFromShare,
  } from "#lib/navigation/report-navigation.svelte.js";
  import Calendar from "@lucide/svelte/icons/calendar";
  import ChevronDown from "@lucide/svelte/icons/chevron-down";
  import ReportHeaderWashDeferred from "#lib/components/reports/ReportHeaderWashDeferred.svelte";
  import { toast } from "svelte-sonner";
  import { onMount } from "svelte";
  import {
    useDateParams,
    setDateParamsContext,
    createSharedRangeUse,
  } from "#lib/hooks/date-params.svelte.js";
  import { createResourceContext } from "#lib/hooks/resource-context.svelte.js";
  import { createReportSlots } from "#lib/hooks/report-slots.svelte.js";
  import { getCustomReports } from "#lib/api/generated/customReports.generated.remote.js";

  let { children } = $props();

  // Filter sidebar state
  let filterSidebarOpen = $state(false);

  // Create shared date params instance and provide via context
  // This is the SINGLE source of truth for all report components.
  // Baseline default is 14 days — the clinical standard for glucose reports
  // (AGP, overview, executive summary). Reports that prefer a shorter/longer
  // window (e.g. readings=7, insulin-delivery=30) adjust via
  // requireDateParamsContext(N); the headline 14-day reports then need no
  // adjustment, so they no longer depend on the adjust-up path resolving.
  // A custom report runs over its own saved range, so its URL is left without the shared one.
  const params = useDateParams(
    14,
    () => !page.route.id?.startsWith("/(authenticated)/reports/custom")
  );
  setDateParamsContext(params);

  // Reports declare whether they read the shared range (`SharedRangeUse`); the range control and the
  // notes for that range are hidden for those that do not.
  const sharedRangeUse = createSharedRangeUse();

  // Create resource context for layout-level loading/error handling
  const resourceCtx = createResourceContext();

  // Filters a report adds to the Filters panel, below the date range, and links it adds to the menu.
  const reportSlots = createReportSlots();
  const menuLinks = $derived(reportSlots.menuLinks?.() ?? []);

  // Whether to use the ResourceGuard (skip for main reports page which has custom design)
  const useResourceGuard = $derived(page.url.pathname !== "/reports");

  const withheld = $derived(
    page.data.isShareHost
      ? withheldFromShare(page.url.pathname, page.data.effectivePermissions ?? [])
      : { scopes: [], whole: false }
  );

  const printCtx = createReportPrintContext();
  const printOrientation = $derived(printCtx.meta.orientation ?? "portrait");

  /** A report that prints sooner shows no progress note. */
  const PROGRESS_AFTER_MS = 600;

  /** Resolves true once the print dialog has run, false when it never opened. */
  async function handlePrint(): Promise<boolean> {
    if (printCtx.printing) return false;
    printCtx.printing = true;
    const url = page.url.href;
    const preparationVersion = printCtx.preparationVersion;
    let progress: string | number | undefined;
    const slow = setTimeout(
      () => (progress = toast.loading("The report is loading for print")),
      PROGRESS_AFTER_MS
    );
    try {
      await printReport(
        () => printCtx.prepare(),
        () => page.url.href === url && printCtx.preparationVersion === preparationVersion,
        printOrientation
      );
      return true;
    } catch (error) {
      console.error("Failed to prepare report for printing:", error);
      toast.error("Could not load the complete report. Try again before printing.");
      return false;
    } finally {
      clearTimeout(slow);
      if (progress !== undefined) toast.dismiss(progress);
      printCtx.printing = false;
    }
  }

  onMount(() => {
    const keydown = (event: KeyboardEvent) => {
      if (
        (event.ctrlKey || event.metaKey) &&
        !event.altKey &&
        !event.shiftKey &&
        event.key.toLowerCase() === Key.P
      ) {
        event.preventDefault();
        void handlePrint();
      }
    };
    window.addEventListener("keydown", keydown);
    return () => window.removeEventListener("keydown", keydown);
  });

  let reportRoot = $state<HTMLElement | null>(null);
  /**
   * The sticky header's height, its page tabs included; 0 before it is measured, or where there is
   * none.
   */
  let headerHeight = $state(0);
  // The header's height before it is measured, so the first paint matches it: the h-14 bar and its
  // border, and a row of page tabs (its border, py-1.5, and a py-1 link of 20px text) where
  // ReportPageSwitcher draws one. Only a row that wraps on a narrow screen is corrected after.
  // The custom report pages draw a single row of 36px and its border instead.
  const customPages = $derived(
    page.url.pathname === "/reports/custom" || page.url.pathname.startsWith("/reports/custom/")
  );
  const tabbed = $derived(
    reportCategories().some((c) => c.pages && c.reports.some((r) => r.href === page.url.pathname))
  );
  const headerFallback = $derived(
    customPages ? "3.5rem + 1px + 37px" : tabbed ? "3.5rem + 1px + 41px" : "3.5rem + 1px"
  );

  /** A saved custom report is headed by its own name. */
  const savedReports = $derived(customPages ? getCustomReports() : null);
  const savedName = $derived.by(() => {
    const at = /^\/reports\/custom\/([^/]+)$/.exec(page.url.pathname)?.[1];
    return at && at !== "new"
      ? (savedReports?.current ?? []).find((r) => r.id === at)?.name
      : undefined;
  });
  $effect(() =>
    installPrintFitFallback(
      () => reportRoot,
      () => printOrientation
    )
  );

  const registryTitles = $derived(
    new Map(reportCategories().flatMap((c) => c.reports.map((r) => [r.href, reportTitle(c, r)])))
  );

  // Extract report name from the URL
  const reportName = $derived.by(() => {
    if (savedName) return savedName;
    const declared =
      registryTitles.get(page.url.pathname) ?? reportSubRouteTitle(page.url.pathname);
    if (declared) return declared;

    return /^\/reports\/?$/.test(page.url.pathname) ? "Reports" : "Report";
  });

  const description = $derived(reportDescription(page.url.pathname));

  // Show the range control only where the report actually reads the range
  const showFilters = $derived(page.url.pathname !== "/reports" && sharedRangeUse.consumed);

  const printPeriod = $derived(
    printCtx.meta.period ??
      (sharedRangeUse.consumed ? { from: params.fromDay, to: params.toDay } : undefined)
  );

  // Format date range for display
  // Read from the resolved range, not the URL: a default range seeded during
  // hydration never reaches the URL, which would otherwise read as no range.
  const dateRangeDisplay = $derived.by(() => {
    const { days } = params.dateRangeInput;
    // eslint-disable-next-line count/no-count-guard -- one day is worded "Today", not counted
    if (days) return days === 1 ? "Today" : `Last ${daysText(days)}`;
    return formatMediumDateRange(params.startDate, params.endDate);
  });
</script>

<svelte:head>
  <title>{reportName} - Nocturne</title>
  {#if description}
    <meta name="description" content={description} />
  {/if}
  <meta name="viewport" content="width=device-width, initial-scale=1.0" />
</svelte:head>

<!-- --headroom-top sits a Headroom panel, or any sticky part of a report, flush under the sticky report
     header and its page tabs; before the header is measured, under the h-14 bar and its border. -->
<div
  class="@container relative min-h-full bg-background"
  style:--headroom-top="calc(var(--app-sticky-top, 0px) + {headerHeight > 0
    ? `${headerHeight}px`
    : headerFallback})"
  bind:this={reportRoot}
  data-report-root
  data-print-orientation={printOrientation}
>
  {#if page.url.pathname !== "/reports"}
    <ReportPrintHeader title={reportName} period={printPeriod} />

    <div
      class="sticky top-(--app-sticky-top,0px) z-20 transition-all duration-300 border-b border-border bg-card print:hidden"
      bind:offsetHeight={headerHeight}
      {@attach loopAnalysisHeaderMark()}
    >
      <!-- At 35% the darkest wash keeps the bar's text above 9:1 in either theme. -->
      <ReportHeaderWashDeferred name={page.url.pathname} class="inset-0 opacity-35" />
      <div class="relative flex h-14 items-center justify-between gap-2 px-3 @md:px-6">
        <!-- Report info -->
        <div class="flex min-w-0 items-center gap-3">
          <h1 class="truncate text-lg font-semibold text-foreground">{reportName}</h1>
          {#if showFilters}
            <Button
              variant="outline"
              size="sm"
              class="hidden shrink-0 @xl:inline-flex"
              onclick={() => (filterSidebarOpen = true)}
              aria-label="Change date range"
            >
              <Calendar class="h-3.5 w-3.5" />
              <span>{dateRangeDisplay}</span>
              <ChevronDown class="h-3 w-3 opacity-60" />
            </Button>
          {/if}
        </div>

        <div class="flex shrink-0 items-center gap-2">
          <ReportActionsMenu
            print={handlePrint}
            printing={printCtx.printing}
            openFilters={showFilters ? () => (filterSidebarOpen = true) : undefined}
            links={menuLinks}
          />
        </div>
      </div>
      <ReportPageSwitcher />
    </div>
  {/if}

  <HistoryLimitNotice class="mx-3 mt-3 w-auto @md:mx-6 print:mx-3" />
  {#if showFilters}
    <!-- Printed too: paper is the only export of a report's statistics. -->
    <ExcludedTimeNotice
      periods={[reportInstants({ from: params.fromDay, to: params.toDay })]}
      class="mx-3 mt-3 w-auto @md:mx-6 print:mx-3"
    />
  {/if}

  {#if withheld.scopes.length > 0}
    <NotAvailable
      parts={withheld.scopes.flatMap((scope) =>
        scope === "treatments.read" ? insulinAndCarbs() : [readScopeName(scope)]
      )}
      class="text-sm"
    />
  {/if}

  <!-- Main Content -->
  <ReportContent padded={useResourceGuard}>
    <!-- Without what it needs, the report would show its figures as 0 or as none recorded. -->
    {#if !withheld.whole}
      {#if useResourceGuard}
        <ResourceGuard
          loading={resourceCtx.loading}
          error={resourceCtx.error}
          hasData={resourceCtx.hasData}
          refreshing={resourceCtx.refreshing}
          errorTitle={resourceCtx.errorTitle}
          onRetry={resourceCtx.refetch}
        >
          {@render children()}
        </ResourceGuard>
      {:else}
        {@render children()}
      {/if}
    {/if}
  </ReportContent>

  <!-- Filter Sidebar -->
  {#if showFilters}
    <ReportsFilterSidebar
      bind:open={filterSidebarOpen}
      onOpenChange={(open) => (filterSidebarOpen = open)}
    />
  {/if}
</div>
