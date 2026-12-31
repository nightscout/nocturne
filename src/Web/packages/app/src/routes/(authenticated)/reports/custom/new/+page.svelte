<!--
  A new custom report: choose a starting question, a ready-made report or a blank report, compose it
  in the workspace with a live preview of each block, then save it under a name. The workspace's
  state is saved with the spec, so the report reopens as it was left. A report page's "Open as custom
  report" link names a ready-made report and its range (see `open-as-custom.ts`): the page opens that
  report, and asks first when it would replace an unsaved new report.
-->
<script lang="ts">
  import { goto, replaceState } from "$app/navigation";
  import { resolve } from "$app/paths";
  import { page } from "$app/state";
  import { shownAddress } from "#lib/navigation/shown-address.js";
  import { isHandedOffSession } from "#lib/components/auth/handed-off-session.js";
  import SignInGate from "#lib/components/auth/SignInGate.svelte";
  import {
    createCustomReport,
    getCustomReportCatalogue,
    getCustomReportTemplates,
  } from "#lib/api/generated/customReports.generated.remote.js";
  import { minuteLabel, spanLabel } from "#lib/components/reports/custom/workspace/clock.js";
  import { Report } from "#lib/components/reports/custom/workspace/report.svelte.js";
  import ReportWorkspace from "#lib/components/reports/custom/workspace/ReportWorkspace.svelte";
  import { specToSave } from "#lib/components/reports/custom/workspace/saved-report.js";
  import SaveControl from "#lib/components/reports/custom/workspace/SaveControl.svelte";
  import StarterList from "#lib/components/reports/custom/workspace/StarterList.svelte";
  import DraftNotice from "#lib/components/reports/custom/workspace/DraftNotice.svelte";
  import DraftConflict from "#lib/components/reports/custom/workspace/DraftConflict.svelte";
  import {
    openRequest,
    specOver,
    withoutRequest,
  } from "#lib/components/reports/custom/workspace/open-as-custom.js";
  import { summarise } from "#lib/components/reports/custom/workspace/report-summary.js";
  import {
    NEW_REPORT,
    ReportDraft,
    draftOwner,
  } from "#lib/components/reports/custom/workspace/report-draft.svelte.js";
  import UnsavedGuard from "#lib/components/shared/UnsavedGuard.svelte";
  import { contextResource } from "#lib/hooks/resource-context.svelte.js";
  import { tick, untrack } from "svelte";
  import { toast } from "svelte-sonner";

  const catalogue = contextResource(() => getCustomReportCatalogue(), {
    errorTitle: "Could not load what a report can show",
  });

  const templates = contextResource(() => getCustomReportTemplates(), {
    errorTitle: "Could not load the ready-made reports",
  });

  /** The report being made, or null while the member chooses a start. */
  let report = $state<Report | null>(null);
  const draft = new ReportDraft(NEW_REPORT, draftOwner(page.data));
  /** Whether the draft this browser keeps was looked for, which is done once the catalogue is known. */
  let looked = false;
  /** The ready-made report a report page asked to open, read once from the link. */
  const asked = openRequest(shownAddress().searchParams);
  /**
   * The report a report page asked to open, held while the member decides what to do with their
   * unsaved report.
   */
  let opening = $state<{ name: string; report: Report } | null>(null);
  /** The ready-made report a link named that this page cannot open, or null. */
  let unopened = $state<string | null>(null);

  $effect(() => {
    const known = catalogue.current;
    if (!known || looked) return;
    // A link that names a ready-made report waits for them, unless they did not load: then the draft opens alone.
    const ready = asked ? (templates.current ?? (templates.error == null ? undefined : [])) : [];
    if (!ready) return;
    looked = true;
    untrack(() => {
      const restored = draft.open(null, null, (d) =>
        Report.fromState(known, d.version, d.state, minuteLabel, spanLabel)
      );
      if (restored) report = restored;
      if (asked) open(known, ready);
    });
  });

  /**
   * Opens the report the link names over its range, asking first when it would replace an unsaved
   * report.
   */
  function open(
    known: NonNullable<typeof catalogue.current>,
    ready: NonNullable<typeof templates.current>
  ) {
    if (!asked) return;
    // eslint-disable-next-line svelte/no-navigation-without-resolve -- the current page's URL minus the hand-off, already resolved
    replaceState(withoutRequest(shownAddress()), page.state);
    const template = ready.find((t) => t.id === asked.template);
    const made = template
      ? Report.fromSpec(known, specOver(template, asked), minuteLabel, spanLabel)
      : null;
    if (!template || !made) {
      unopened = asked.template;
      return;
    }
    if (report !== null) opening = { name: template.name, report: made };
    else void begin(made);
  }

  $effect(() => {
    if (report) draft.keep(report);
  });

  /**
   * Opens the workspace on `made` at the top of the page: a start chosen low in the list leaves the
   * page scrolled.
   */
  async function begin(made: Report | null) {
    if (made) draft.begin(made);
    report = made;
    await tick();
    for (const scroller of [document.querySelector("main"), document.scrollingElement])
      scroller?.scrollTo({ top: 0 });
  }

  function discard() {
    draft.clear();
    report = null;
  }

  async function save(made: Report, name: string) {
    const saved = await createCustomReport({ name, spec: specToSave(made) });
    draft.clear();
    toast.success("Nocturne saved the report.");
    await goto(resolve("/(authenticated)/reports/custom/[id]", { id: saved.id ?? "" }));
  }
</script>

<div class="@container space-y-6">
  {#if page.data.limitTo24Hours === true}
    <p class="text-sm text-muted-foreground" role="status" data-testid="clamped-note">
      Your access is limited to the last 24 hours. It cannot create reports.
    </p>
  {:else if isHandedOffSession()}
    <SignInGate reason="Sign in again to make a report." />
  {:else if catalogue.current}
    {@const current = catalogue.current}
    {#if unopened}
      <p class="text-sm text-muted-foreground" role="status" data-testid="template-not-found">
        Nocturne could not open the ready-made report "{unopened}".
      </p>
    {/if}
    {#if opening && report}
      {@const replacing = opening}
      <DraftConflict
        kind="open"
        mine={summarise(report, "Your new report")}
        theirs={summarise(replacing.report, replacing.name)}
        changedAt={null}
        onkeep={() => (opening = null)}
        ondiscard={() => {
          const made = replacing.report;
          opening = null;
          draft.clear();
          void begin(made);
        }}
      />
    {/if}
    {#if report === null}
      <StarterList
        onstart={(starter) => begin(new Report(current, starter, minuteLabel, spanLabel))}
        templates={templates.current ?? []}
        ontemplate={(template) =>
          begin(Report.fromSpec(current, template.spec, minuteLabel, spanLabel))
        }
      />
    {:else}
      {@const made = report}
      {#if draft.restored}
        <DraftNotice ondiscard={discard} discardLabel="Discard and start again" />
      {/if}
      {#key made}
        <ReportWorkspace report={made} onrestart={discard}>
          {#snippet actions(problem: string | null)}
            <SaveControl report={made} reason={problem} onsave={(name) => save(made, name)} />
          {/snippet}
        </ReportWorkspace>
      {/key}
    {/if}
  {/if}
</div>

<UnsavedGuard dirty={draft.dirty} kept={draft.kept} keeps={draft.keeps} />
