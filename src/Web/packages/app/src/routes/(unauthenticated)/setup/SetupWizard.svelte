<script lang="ts">
  import { browser } from "$app/env";
  import { beforeNavigate, goto } from "$app/navigation";
  import { resolve } from "$app/paths";
  import { page } from "$app/state";
  import { isHandedOffSession } from "#lib/components/auth/handed-off-session.js";
  import { onMount, tick, untrack } from "svelte";
  import { prefersReducedMotion } from "svelte/motion";
  import ArrowRight from "@lucide/svelte/icons/arrow-right";
  import ArrowLeft from "@lucide/svelte/icons/arrow-left";
  import Sprout from "@lucide/svelte/icons/sprout";
  import Cable from "@lucide/svelte/icons/cable";
  import ShieldAlert from "@lucide/svelte/icons/shield-alert";
  import { Button } from "#lib/components/ui/button/index.js";
  import { completeOnboarding } from "#lib/api/generated/passkeys.generated.remote.js";
  import { markSetupComplete } from "./setup.remote";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import { Progress } from "#lib/components/ui/progress/index.js";
  import {
    getServicesOverview,
    getActiveDataSources,
    getUploaderSetup,
  } from "#lib/api/generated/services.generated.remote.js";

  import {
    getPatientRelationship,
    setPatientRelationship,
    getUnitsAndTimezone,
    setUnitsAndTimezone,
  } from "#lib/api/generated/tenantSettings.generated.remote.js";
  import { applyPreferences, type GlucoseUnits } from "#lib/stores/appearance-store.svelte.js";
  import { isGlucoseUnits } from "#lib/utils/formatting.js";
  import { patientVoice } from "#lib/onboarding/patient-voice.svelte.js";
  import { resumeMigration, startOrResumeMigration } from "./migration-session";
  import { clearSetupProgress, readSetupProgress, writeSetupProgress } from "./setup-progress";
  import { connectedSource, type SetupResume } from "./setup-resume";
  import { setupRefusalMessage } from "./setup-refusal.svelte";
  import { holdsUnsavedSignIn } from "#lib/components/auth/unsaved-sign-in.js";
  import { FormError } from "#lib/forms/index.js";
  import { watchImport } from "#lib/migration/background-import.svelte.js";
  import {
    CODED_WRITE_SURFACE,
    describeRemoteError,
    describeSubmitError,
  } from "#lib/forms/submit-error.js";
  import { migrationProblemMessages } from "#lib/migration/migration-failure-copy.svelte.js";
  import type {
    UploaderApp,
    DataSourceInfo,
    PatientRelationship,
    UnitsAndTimezoneDto,
  } from "@nocturne/api-client";

  import StepSidebar from "./StepSidebar.svelte";
  import SetupChrome from "./SetupChrome.svelte";
  import PlanBadge from "#lib/setup-plan/PlanBadge.svelte";
  import PlanInSteps from "#lib/setup-plan/PlanInSteps.svelte";
  import { connectedSources, planParts, type PlanSteps } from "#lib/setup-plan/plan-marks.js";
  import PlanQuestion from "#lib/setup-plan/PlanQuestion.svelte";
  import { guidePlan } from "#lib/setup-plan/guide-plan.svelte.js";
  import { plannedProducts } from "#lib/setup-plan/plan-meaning.svelte.js";
  import { satisfiesScope } from "#lib/authorization/scopes.js";
  import TenantIdentity from "./steps/TenantIdentity.svelte";
  import AccountCreation from "./steps/AccountCreation.svelte";
  import WhoFor from "./steps/WhoFor.svelte";
  import UnitsAndTimezone from "./steps/UnitsAndTimezone.svelte";
  import PathChoice from "./steps/PathChoice.svelte";
  import NightscoutConnect from "./steps/NightscoutConnect.svelte";
  import DataSourceSelectionView from "#lib/components/connectors/DataSourceSelectionView.svelte";
  import ConnectorSetup from "#lib/components/connectors/ConnectorSetup.svelte";
  import UploaderSetupView from "#lib/components/connectors/UploaderSetupView.svelte";
  import ImportProgress from "./steps/ImportProgress.svelte";
  import Finish, { type ImportResult, type SourceResult } from "./steps/Finish.svelte";
  import StepArtwork, { type StepArt } from "./StepArtwork.svelte";
  import { retainQuery } from "#lib/api/retain-query.svelte.js";
  import { fresh } from "#lib/api/fresh-query.js";
  import { getAllConnectorStatus } from "#lib/api/generated/configurations.generated.remote.js";
  import type { RemoteQuery } from "$app/server";

  let {
    onAtEnd,
  }: {
    /** Told true once the end of setup is recorded and on screen, and false when the person goes on. */
    onAtEnd?: (atEnd: boolean) => void;
  } = $props();

  // Auth check is handled server-side in +page.server.ts:
  // - setupRequired=true → show two-step setup (tenant identity → account creation)
  // - Subjects exist but not authenticated → redirect to /auth/login, or SetupClosed on the way
  //   back from a refused provider sign-in
  // - Authenticated → show onboarding wizard

  // ── HTTPS guard ─────────────────────────────────────────────────────
  const httpsRequired = $derived(
    browser &&
      window.location.protocol !== "https:" &&
      !window.location.hostname.match(/^(localhost|127\.0\.0\.1|::1|\[::1\])$/)
  );

  // ── Setup phase (pre-auth) ──────────────────────────────────────────
  let accountCreated = $state(false);
  const setupRequired = $derived(!accountCreated && page.data?.setupRequired === true);

  type StepDef = { id: string; label: string; short: string; art: StepArt };

  const SETUP_STEPS = [
    { id: "tenant", label: "Name your instance", short: "Instance", art: "welcome" },
    { id: "account", label: "Create your account", short: "Account", art: "account" },
  ] as const satisfies readonly StepDef[];

  // If the tenant already exists (user abandoned after step 1), skip to account creation.
  // page.data is resolved before render, so this is correct at init time.
  let setupStepIndex = $state(page.data?.tenantExists === true ? 1 : 0);
  let furthestSetupStep = $state(page.data?.tenantExists === true ? 1 : 0);

  // Why a provider sign-in came back without a session, until the owner tries again.
  let refusal = $state(setupRefusalMessage(page.url, { closed: false }));

  function handleTenantCreated(_slug: string) {
    setupStepIndex = 1;
    furthestSetupStep = 1;
  }

  /** Another account's setup starts, so what an earlier one left behind does not apply. */
  function handleAccountAttempt() {
    refusal = null;
    clearSetupProgress();
  }

  function handleAccountCreated() {
    // Flip client-side — no server round-trip needed. The user just
    // registered; we already have auth cookies. Trying to reload or goto
    // the same URL hits a redirect loop because +page.server.ts falls
    // through to the /auth/login redirect before hooks recognise the
    // freshly-set session.
    // Reactive queries auto-activate when setupRequired becomes false.
    accountCreated = true;
  }

  // ── State ───────────────────────────────────────────────────────────
  /** Null until the person selects a path or goes on from the step that asks for it. */
  let pickedPath = $state<"fresh" | "migration" | null>(null);
  const path = $derived(
    pickedPath ??
      (plannedProducts(guidePlan.accepted, "migration").length > 0 ? "migration" : "fresh")
  );
  let stepIndex = $state(0);
  let furthestStep = $state(0);
  let selectedConnectorId = $state<string | null>(null);
  let selectedUploader = $state<UploaderApp | null>(null);
  // ── Reactive service queries (auto-activate when setup completes) ──
  // query() returns reactive objects anchored to this component's lifecycle.
  // They cannot be awaited in event handlers — must live in $derived context.
  const servicesQuery = $derived(!setupRequired ? getServicesOverview() : null);
  const dataSourcesQuery = $derived(!setupRequired ? getActiveDataSources() : null);
  const relationshipQuery = $derived(!setupRequired ? getPatientRelationship() : null);
  const uploaderSetupQuery = $derived(
    selectedUploader?.id ? getUploaderSetup(selectedUploader.id) : null
  );
  retainQuery(() => servicesQuery);
  retainQuery(() => dataSourcesQuery);
  retainQuery(() => uploaderSetupQuery);
  retainQuery(() => relationshipQuery);

  const servicesData = $derived(servicesQuery?.current ?? null);
  const activeDataSources = $derived<DataSourceInfo[]>(dataSourcesQuery?.current ?? []);
  const uploaderSetupResponse = $derived(uploaderSetupQuery?.current ?? null);
  const servicesLoading = $derived(
    servicesQuery == null ||
      servicesQuery.current === undefined ||
      dataSourcesQuery == null ||
      dataSourcesQuery.current === undefined
  );
  let importProgress = $state(0);
  let importResult = $state<ImportResult>(null);
  // The import step blocks until the run ends or its status can no longer be followed.
  let importSettled = $state(false);
  let sourceResult = $state<SourceResult>(null);
  /** What the site itself says at the end, where this tab connected nothing. */
  let siteSource = $state<SourceResult | undefined>(undefined);
  let migrationJobId = $state<string | undefined>(undefined);
  let migrationStartError = $state<string | undefined>(undefined);
  // The import starts after the units step, from the Nightscout connection saved before it.
  let nightscoutConnected = $state(false);
  let navigating = false;

  // Until the step is answered here, it shows the tenant's stored answer.
  let chosenRelationship = $state<PatientRelationship | undefined>(undefined);
  let chosenName = $state<string | undefined>(undefined);
  let relationshipError = $state<string | undefined>(undefined);
  const relationship = $derived(chosenRelationship ?? relationshipQuery?.current?.relationship);
  const patientName = $derived(chosenName ?? relationshipQuery?.current?.patientName ?? "");
  const voice = $derived(patientVoice({ relationship, patientName }));

  // ── Onboarding step definitions (post-auth) ────────────────────────
  const importLabel = $derived(
    voice.kind === "self"
      ? "Import your history"
      : voice.kind === "named"
        ? `Import ${voice.name}'s history`
        : "Import the history"
  );

  const STEPS = $derived({
    fresh: [
      { id: "who", label: "Who it is for", short: "Who", art: "who" },
      { id: "path", label: "Choose your path", short: "Path", art: "welcome" },
      { id: "units", label: "Units and timezone", short: "Units", art: "units" },
      { id: "cgm", label: "Connect a data source", short: "Source", art: "source" },
      { id: "sync", label: "Configure & sync", short: "Setup", art: "source" },
      { id: "finish", label: "Finish", short: "Done", art: "done" },
    ],
    migration: [
      { id: "who", label: "Who it is for", short: "Who", art: "who" },
      { id: "path", label: "Choose your path", short: "Path", art: "welcome" },
      { id: "connect", label: "Connect Nightscout", short: "Connect", art: "source" },
      { id: "units", label: "Units and timezone", short: "Units", art: "units" },
      { id: "import", label: importLabel, short: "Import", art: "import" },
      { id: "finish", label: "Finish", short: "Done", art: "done" },
    ],
  } as const satisfies Record<string, readonly StepDef[]>);

  /** The step that asks for the path. It and those before it are the same on each path. */
  const PATH_STEP = 1;
  const steps = $derived(STEPS[path]);
  const currentStep = $derived(steps[stepIndex]);
  const onUnits = $derived(currentStep?.id === "units");

  type UnitsQuery = ReturnType<typeof getUnitsAndTimezone>;

  // Read on the step itself, so a Nightscout saved just before it is asked for its settings.
  const unitsQuery = $derived(
    !setupRequired && onUnits
      ? getUnitsAndTimezone({
          locale: browser ? navigator.language : undefined,
          fromNightscout: path === "migration" && nightscoutConnected,
        })
      : null
  );
  retainQuery(() => unitsQuery);

  // Kit can still hold what a Nightscout answered that was replaced since, so each visit to the
  // step waits for an answer of its own. It asks after the visit before has its answer, because Kit
  // takes the answers in the order in which they come.
  let unitsRead = $state.raw<{ query: UnitsQuery; answer?: UnitsAndTimezoneDto }>();
  let lastUnitsRead = Promise.resolve();
  $effect.pre(() => {
    const query = unitsQuery;
    if (!query) return;
    untrack(setChoicesAside);
    lastUnitsRead = lastUnitsRead.then(() => readUnits(query));
  });

  async function readUnits(query: UnitsQuery) {
    if (unitsQuery !== query) return;
    const answer = await query.refresh().then(
      () => query.current,
      () => undefined
    );
    if (unitsQuery !== query) return;
    if (answer) takeChoicesBack(answer);
    unitsRead = { query, answer };
  }

  const readingUnits = $derived(!!unitsQuery && unitsRead?.query !== unitsQuery);
  const unitsAnswer = $derived(readingUnits ? undefined : unitsRead?.answer);
  const browserTimezone = browser ? Intl.DateTimeFormat().resolvedOptions().timeZone : "";
  let chosenUnits = $state<GlucoseUnits | undefined>(undefined);
  let chosenTimezone = $state<string | undefined>(undefined);

  // What the person chose on an earlier visit holds until Nightscout says something else than it
  // said then: another answer can be of another site.
  let earlierChoices: { units?: GlucoseUnits; timezone?: string } = {};
  let nightscoutSaid: string | undefined;

  function setChoicesAside() {
    earlierChoices = {
      units: chosenUnits ?? earlierChoices.units,
      timezone: chosenTimezone ?? earlierChoices.timezone,
    };
    chosenUnits = chosenTimezone = undefined;
  }

  function takeChoicesBack(answer: UnitsAndTimezoneDto) {
    const says = JSON.stringify([answer.nightscout ?? null, !!answer.nightscoutUnavailable]);
    if (nightscoutSaid === undefined || says === nightscoutSaid) {
      chosenUnits ??= earlierChoices.units;
      chosenTimezone ??= earlierChoices.timezone;
    }
    earlierChoices = {};
    nightscoutSaid = says;
  }

  let unitsError = $state<string | undefined>(undefined);
  const units = $derived(
    chosenUnits ??
      (isGlucoseUnits(unitsAnswer?.glucoseUnits) ? unitsAnswer.glucoseUnits : undefined)
  );
  // Before the answer, this device's zone would stand in for one that is saved or in Nightscout.
  const timezone = $derived(
    chosenTimezone ?? (unitsAnswer ? (unitsAnswer.timezone ?? browserTimezone) : "")
  );

  // Both phases share one layout; these pick the phase's steps.
  const activeSteps: readonly StepDef[] = $derived(setupRequired ? SETUP_STEPS : steps);
  const activeIndex = $derived(setupRequired ? setupStepIndex : stepIndex);
  const activeFurthest = $derived(setupRequired ? furthestSetupStep : furthestStep);
  const activeStep = $derived(activeSteps[activeIndex]);
  const progressPct = $derived(
    activeSteps.length <= 1 ? 100 : (activeIndex / (activeSteps.length - 1)) * 100
  );
  let stepCard = $state<HTMLElement>();
  let shownStepId: string | undefined;

  // The steps share one card, so a step change keeps the scroll position and the focused
  // button. Bring the card back into view and land keyboard and screen-reader users on the new
  // heading.
  $effect(() => {
    const id = activeStep?.id;
    const previous = shownStepId;
    shownStepId = id;
    if (previous === undefined || previous === id) return;
    void tick().then(() => {
      if (!stepCard) return;
      if (stepCard.getBoundingClientRect().top < 0) {
        stepCard.scrollIntoView({
          block: "start",
          behavior: prefersReducedMotion.current ? "auto" : "smooth",
        });
      }
      focusHeading();
    });
  });

  function focusHeading() {
    const heading = stepCard?.querySelector<HTMLElement>("h1");
    if (!heading) return;
    heading.tabIndex = -1;
    heading.focus({ preventScroll: true });
  }

  const importStopped = $derived(
    currentStep?.id === "import" && (importResult === "failed" || migrationStartError !== undefined)
  );
  const importBlocking = $derived(activeStep?.id === "import" && !importSettled);

  function handleJumpToStep(index: number) {
    // Recovery codes on the account step are shown once, and another step would take them away.
    if (importBlocking || index > activeFurthest || holdsUnsavedSignIn()) return;
    if (setupRequired) setupStepIndex = index;
    else void navigateTo(index);
  }

  const artProgress = $derived(currentStep?.id === "import" ? importProgress / 100 : undefined);

  // ── Data source loading ──────────────────────────────────────────────
  const connectors = $derived(servicesData?.availableConnectors ?? []);
  const uploaderApps = $derived(servicesData?.uploaderApps ?? []);

  // ── Navigation ──────────────────────────────────────────────────────
  // A fresh ImportProgress settles again on its own, so leaving the step forgets it.
  function goToStep(index: number) {
    if (index > PATH_STEP) pickedPath = path;
    stepIndex = index;
    furthestStep = Math.max(furthestStep, index);
    importSettled = false;
    resumed = false;
  }

  /** The steps after this one belong to the path, so another path has not reached any of them. */
  function choosePath(chosen: "fresh" | "migration") {
    if (chosen !== path) furthestStep = stepIndex;
    pickedPath = chosen;
  }

  // ── Plan of the setup guide ─────────────────────────────────────────
  // The first account of a site owns it, and its permissions come only with the next page load.
  const ownsSite = $derived(
    !setupRequired && (accountCreated || satisfiesScope(page.data?.effectivePermissions ?? [], "*"))
  );

  const MIGRATION_CONNECTOR = "nightscout";

  // The list of connectors was read before a source is saved here, so a save counts by itself.
  let savedSources = $state.raw<string[]>([]);
  const connectedNow = $derived(
    new Set([
      ...connectedSources(servicesData?.availableConnectors ?? [], activeDataSources),
      ...savedSources,
      ...(nightscoutConnected ? [MIGRATION_CONNECTOR] : []),
    ])
  );

  const planNow = $derived(
    planParts(guidePlan.accepted, {
      stage: "core",
      connected: connectedNow,
      nightscout: path === "migration",
    })
  );

  /** The step on the screen signs in to a service of the plan. */
  const planHere = $derived.by(() =>
    currentStep?.id === "connect"
      ? planNow.marked.includes(MIGRATION_CONNECTOR)
      : planNow.marked.some((id) => id === planSteps.configuring)
  );

  const planSteps = $derived.by<PlanSteps>(() => {
    const indexOf = (step: string) => {
      const index = steps.findIndex(({ id }) => id === step);
      return index < 0 ? null : index;
    };
    return {
      current: stepIndex,
      path: PATH_STEP,
      connect: indexOf("connect"),
      source: indexOf("cgm"),
      configuring:
        currentStep?.id === "sync" ? (selectedConnectorId ?? selectedUploader?.id ?? null) : null,
    };
  });

  // ── What the site already has ───────────────────────────────────────
  const resume: SetupResume | null = page.data?.resume ?? null;
  const resumePath =
    resume?.step === "finish" ? resume.path : resume?.step ? "migration" : undefined;
  let resumed = $state(false);

  /** Opens the first step that is still to do, for a person who comes back without a place here. */
  function openAtResume(point: SetupResume) {
    pickedPath = resumePath ?? null;
    stepIndex = steps.findIndex(({ id }) => id === point.step);
    furthestStep = stepIndex;
    nightscoutConnected = point.step === "units" || ("nightscout" in point && point.nightscout);
    if (point.step === "import") migrationJobId = point.jobId;
    if (point.step === "finish") {
      if (point.path === "migration") importResult = point.importResult;
      else sourceResult = point.source;
    }
    resumed = true;
  }

  // Before the first render, so the server already sends the right step.
  if (resume) untrack(() => openAtResume(resume));

  const alreadyDone = $derived.by(() => {
    if (!resumed || resume?.step !== "units") return null;
    return resume.startsImport
      ? "Nightscout is already connected. The import starts after this step."
      : "Nightscout is already connected.";
  });

  /** What the import step says of an import that was there before the page opened. */
  const foundImport = $derived.by(() => {
    if (!resumed || resume?.step !== "import") return undefined;
    return resume.live ? "running" : "stopped";
  });

  // ── Progress over a reload ──────────────────────────────────────────
  let progressRestored = $state(false);

  // After hydration, since the server cannot read what the browser stored.
  onMount(() => {
    // A signed-out load can be an API that did not answer, so it leaves the stored progress alone.
    if (!setupRequired) void restoreProgress();
    progressRestored = true;
  });

  async function restoreProgress() {
    const stored = readSetupProgress(STEPS);
    if (!stored || isBehindSite(stored)) {
      if (resume?.step === "import" && resume.live) watchImport(resume.jobId);
      return;
    }
    resumed = false;
    migrationJobId = undefined;
    recorded = stored.recorded && page.data?.hub === true;
    pickedPath = stored.path;
    furthestStep = stored.furthest;
    sourceResult = stored.source;
    importResult = stored.importResult;
    if (path === "migration") nightscoutConnected = stored.connector === MIGRATION_CONNECTOR;
    else selectedConnectorId = stored.connector;

    const id = steps[stored.step]?.id;
    // A phone app's setup is not stored, so its step has nothing to show: choose again.
    if (id === "sync" && !selectedConnectorId) stepIndex = stored.step - 1;
    else if (id === "import" && nightscoutConnected) await restoreImport(stored.step);
    else stepIndex = stored.step;
    resumed = path === resumePath && currentStep?.id === resume?.step;
  }

  /**
   * Whether setup went further in another browser than here. A tab that is on another path, or that
   * still gets a source, keeps its place: the person is at work there.
   */
  function isBehindSite(stored: NonNullable<ReturnType<typeof readSetupProgress>>) {
    if (!resume) return false;
    if (stored.path === null) return true;
    if (stored.path !== "migration" || resumePath !== "migration") return false;
    const furthest = steps[stored.furthest]?.id;
    if (furthest === "connect" && resume.step === "units" && !resume.secret) return false;
    return stored.furthest < steps.findIndex(({ id }) => id === resume.step);
  }

  /**
   * Goes on watching the import of this setup, or shows the one that stopped. A reload is no
   * request to start one, so with neither the person is on the step before, whose Continue starts
   * it.
   */
  async function restoreImport(importIndex: number) {
    stepIndex = importIndex - 1;
    navigating = true;
    try {
      migrationJobId = await resumeMigration().catch(() => undefined);
      if (migrationJobId) watchImport(migrationJobId);
      else if (resume?.step === "import" && !resume.live) migrationJobId = resume.jobId;
      else return;
      goToStep(importIndex);
    } finally {
      navigating = false;
    }
  }

  $effect(() => {
    if (!progressRestored || setupRequired || left) return;
    const step = steps[stepIndex];
    const furthest = steps[furthestStep];
    if (!step || !furthest) return;
    writeSetupProgress({
      path: pickedPath,
      step: step.id,
      furthest: furthest.id,
      connector:
        path === "fresh" ? selectedConnectorId : nightscoutConnected ? MIGRATION_CONNECTOR : null,
      source: sourceResult,
      importResult,
      recorded,
    });
  });

  // ── The end of setup ────────────────────────────────────────────────
  let recorded = $state(false);
  let recordFailed = $state(false);
  const atEnd = $derived(currentStep?.id === "finish");

  $effect(() => {
    if (progressRestored && atEnd) untrack(() => void recordAtEnd());
  });

  $effect(() => {
    if (progressRestored && atEnd && path === "fresh" && !sourceResult)
      untrack(() => void readSiteSource());
  });

  /** Another browser can have connected a source while this tab was open. */
  async function readSiteSource() {
    siteSource = undefined;
    const read = <T>(query: RemoteQuery<T>) => fresh(query).catch(() => undefined);
    const [connectors, dataSources] = await Promise.all([
      read(getAllConnectorStatus()),
      read(getActiveDataSources()),
    ]);
    siteSource = connectedSource({ connectors, dataSources });
  }

  // The person can close the page here, so the end is recorded on arrival. The cookies that let this
  // browser into the app and end its setup of the site belong to leaving (`markSetupComplete`).
  async function recordAtEnd() {
    if (recorded) return;
    recordFailed = false;
    try {
      await completeOnboarding();
      recorded = true;
      recordFailed = false;
    } catch {
      // The finish step words any refusal the same way, and its button tries again.
      recordFailed = !recorded;
    }
  }

  $effect(() => {
    if (recorded) untrack(() => onAtEnd?.(true));
  });

  let left = $state(false);

  /** A setup that is recorded and left has no place to go back to. */
  function forgetProgress() {
    left = true;
    clearSetupProgress();
  }

  // A reload keeps the end on screen. Going on to another page is the end of it.
  beforeNavigate(({ willUnload }) => {
    if (recorded && !willUnload) forgetProgress();
  });

  /** Records setup as complete on the way out, and says whether the server has it. */
  async function finishSetup() {
    try {
      const result = await markSetupComplete();
      recorded ||= result?.completed === true;
    } catch {
      // The next line tells the person, and the same button tries again.
    }
    recordFailed = !recorded;
    if (recorded) forgetProgress();
    return recorded;
  }

  function handleBack() {
    if (stepIndex > 0) goToStep(stepIndex - 1);
  }

  function handleNext() {
    if (stepIndex < steps.length - 1) return navigateTo(stepIndex + 1);
  }

  /**
   * Moves forward or back, starting the Nightscout import on the way into its step by any route. A
   * forward move from before the import lands on it rather than past it, so the import is always
   * started and watched before the finish.
   */
  async function navigateTo(index: number) {
    if (navigating) return;
    const importIndex = steps.findIndex((s) => s.id === "import");
    if (importIndex < 0 || index <= stepIndex || stepIndex >= importIndex || index < importIndex) {
      goToStep(index);
      return;
    }

    navigating = true;
    try {
      await startImport();
      goToStep(importIndex);
    } finally {
      navigating = false;
    }
  }

  function handleWhoForSkip() {
    chosenRelationship = undefined;
    chosenName = undefined;
    relationshipError = undefined;
    handleNext();
  }

  // Saves only an answer that differs from the stored one. The server's reply replaces the local
  // edit, since a cleared name leaves the stored one in place.
  async function handleWhoForContinue() {
    const stored = relationshipQuery?.current;
    const changed =
      relationship !== stored?.relationship || patientName.trim() !== (stored?.patientName ?? "");
    if (relationship && changed) {
      try {
        relationshipError = undefined;
        const saved = await setPatientRelationship({
          relationship,
          patientName: patientName.trim() || undefined,
        });
        chosenRelationship = saved.relationship;
        chosenName = saved.patientName ?? "";
      } catch (err) {
        relationshipError = describeSubmitError(err, "We could not save your answer.");
        return;
      }
    }
    handleNext();
  }

  let unitsSaving = $state(false);

  // Skip saves too: the step shows a checked unit, and leaving without saving would put the app
  // in mg/dL whatever was shown. Only a step that shows no unit leaves without one.
  async function handleUnitsLeave() {
    if (unitsSaving) return;
    unitsSaving = true;
    try {
      if (units && timezone) {
        unitsError = undefined;
        await setUnitsAndTimezone({ glucoseUnits: units, timezone });
        applyPreferences({ glucoseUnits: units }, { refreshCookie: true });
      }
      await handleNext();
    } catch (err) {
      unitsError = describeSubmitError(err, "We could not save your units and timezone.");
    } finally {
      unitsSaving = false;
    }
  }

  async function handleExitSetup() {
    await finishSetup();
    await goto(resolve(""), { refreshAll: true });
  }

  // The core ends on the setup hub, which /setup serves only once the server has recorded the
  // core as complete; until then /setup is still the core, so a failure stays here to be retried.
  async function handleContinueToHub() {
    if (!(await finishSetup())) return;
    onAtEnd?.(false);
    await goto(resolve("setup"), { refreshAll: true });
  }

  async function handleTakeTour() {
    await finishSetup();
    // eslint-disable-next-line svelte/no-navigation-without-resolve -- the resolved dashboard route plus a ?coach= param
    await goto(`${resolve("")}?coach=quick-tour`, { refreshAll: true });
  }

  function handleSelectConnector(id: string) {
    selectedConnectorId = id;
    selectedUploader = null;
    handleNext();
  }

  function handleSelectUploader(app: UploaderApp) {
    selectedUploader = app;
    selectedConnectorId = null;
    // uploaderSetupQuery auto-fetches reactively when selectedUploader.id changes
    handleNext();
  }

  function goToConnect() {
    goToStep(steps.findIndex((s) => s.id === "connect"));
  }

  function goToFinish() {
    const finishIdx = steps.findIndex((s) => s.id === "finish");
    if (finishIdx >= 0) goToStep(finishIdx);
  }

  function handleConnectorSaved() {
    sourceResult = "connector-saved";
    if (selectedConnectorId) savedSources = [...savedSources, selectedConnectorId];
    goToFinish();
  }

  function handleUploaderReceiving() {
    sourceResult = "uploader-receiving";
    if (selectedUploader?.id) savedSources = [...savedSources, selectedUploader.id];
    goToFinish();
  }

  // The Nightscout history import is started from the saved connector. It lives here (a
  // deliberate action after the user connects their source) rather than auto-firing inside the
  // progress view, so it runs in the onboarding tenant's own request context.

  // startOrResumeMigration reuses an import that is running or that copied something, so any other
  // is replaced rather than watched again.
  async function startImport() {
    if (path !== "migration" || !nightscoutConnected) return;
    try {
      migrationStartError = undefined;
      migrationJobId = undefined;
      importResult = null;
      migrationJobId = await startOrResumeMigration(MIGRATION_CONNECTOR);
      // The app follows the run from here, whichever way setup is left.
      if (migrationJobId) watchImport(migrationJobId);
    } catch (err) {
      migrationStartError = describeRemoteError(
        err,
        "Could not start the import. Try again.",
        CODED_WRITE_SURFACE,
        migrationProblemMessages()
      );
    }
  }

  // The recent data is in, so the app has something to show: setup ends on the dashboard, where
  // the app's own notice follows the rest of the run. Where the server cannot record setup as
  // finished, the finish step says the same and offers the retry.
  async function handleRecentDataReady() {
    if (!(await finishSetup())) {
      goToFinish();
      return;
    }
    await goto(resolve(""), { refreshAll: true });
  }

  // Counts the runs this visit to the step has watched, so a retry mounts a fresh ImportProgress.
  let importAttempt = $state(0);
  let retryingImport = $state(false);

  async function retryImport() {
    retryingImport = true;
    resumed = false;
    try {
      await startImport();
      importSettled = false;
      importProgress = 0;
      importAttempt++;
    } finally {
      retryingImport = false;
    }
    // The button that had the focus is gone.
    await tick();
    focusHeading();
  }
</script>

<svelte:head>
  <title>Get Started - Nocturne</title>
</svelte:head>

<SetupChrome>
  {#snippet actions()}
    {#if !setupRequired}
      <!-- Marks onboarding complete on the server so it is not offered again. -->
      <Button variant="ghost-muted" size="xs" onclick={handleExitSetup}>Exit setup</Button>
    {/if}
  {/snippet}

  {#if httpsRequired}
    <div class="w-full max-w-lg mx-auto text-center py-20">
      <div class="rounded-2xl border border-destructive/20 bg-destructive/5 p-8">
        <ShieldAlert class="mx-auto mb-4 h-12 w-12 text-destructive" />
        <h2 class="text-xl font-semibold mb-3">HTTPS required</h2>
        <p class="text-muted-foreground text-sm leading-relaxed">
          Nocturne requires a secure connection. Open this site using
          <strong class="text-foreground">https://</strong>
          instead of http://.
        </p>
        <p class="text-muted-foreground text-xs mt-4">
          Passkey authentication and secure cookies require HTTPS to function.
        </p>
      </div>
    </div>
  {:else}
    <div class="mx-auto w-full max-w-280">
      <PlanQuestion
        stage="core"
        owner={ownsSite}
        known={{ connected: connectedNow, nightscout: path === "migration" }}
      >
        {#snippet inUse()}<PlanInSteps parts={planNow} steps={planSteps} />{/snippet}
        <div class="@container/wizard">
          <div
            class="w-full max-w-280 mx-auto grid grid-cols-1 gap-6 @4xl/wizard:grid-cols-[240px_minmax(0,1fr)] @4xl/wizard:gap-10 @6xl/wizard:grid-cols-[320px_minmax(0,1fr)] @6xl/wizard:gap-14 items-start"
          >
            <aside class="@4xl/wizard:sticky @4xl/wizard:top-8">
              <StepSidebar
                path={setupRequired ? "fresh" : path}
                currentStep={activeIndex}
                furthestStep={activeFurthest}
                steps={activeSteps}
                {voice}
                onJumpToStep={handleJumpToStep}
              />
            </aside>

            <section
              bind:this={stepCard}
              class="@container/card relative rounded-3xl border bg-card text-card-foreground shadow-sm overflow-clip @4xl/wizard:min-h-135 flex flex-col"
            >
              <div
                class="flex items-center justify-between flex-wrap gap-2.5 px-4 py-3.5 @xl/card:px-7 @xl/card:py-5 border-b"
              >
                <div class="flex items-center gap-3 text-xs text-muted-foreground">
                  <span>Step {activeIndex + 1} of {activeSteps.length}</span>
                  <span aria-hidden="true">·</span>
                  <span>{activeStep?.short}</span>
                </div>
                <div class="flex items-center gap-3">
                  {#if !setupRequired}
                    <Badge variant="secondary">
                      {#if path === "migration"}
                        <Cable />
                        Nightscout migration
                      {:else}
                        <Sprout />
                        Fresh start
                      {/if}
                    </Badge>
                  {/if}
                  <Progress value={progressPct} class="h-1 w-30" aria-label="Setup progress" />
                </div>
              </div>

              <div
                class="flex-1 px-1 py-3 @lg/card:px-5 @max-4xl/wizard:[&_:is(input,select,textarea,[role=combobox],[role=radio])]:scroll-mb-24"
              >
                <StepArtwork
                  art={activeStep?.art ?? "welcome"}
                  progress={artProgress}
                  class="mx-auto mt-4 size-28 @xl/card:size-40 @4xl/wizard:size-48"
                />
                {#if planHere}
                  <div class="flex justify-center px-4 pt-4"><PlanBadge /></div>
                {/if}
                {#if setupRequired}
                  <FormError issues={refusal} focusOnShow class="mx-4 mt-4" />
                {/if}
                {#if alreadyDone}
                  <p
                    class="mx-4 mt-4 text-center text-sm text-muted-foreground"
                    role="status"
                    data-testid="already-done"
                  >
                    {alreadyDone}
                  </p>
                {/if}
                {#if activeStep?.id === "tenant"}
                  <TenantIdentity onComplete={handleTenantCreated} />
                {:else if activeStep?.id === "account"}
                  <AccountCreation
                    onComplete={handleAccountCreated}
                    onAttempt={handleAccountAttempt}
                  />
                {:else if activeStep?.id === "who"}
                  <WhoFor
                    bind:relationship={() => relationship, (value) => (chosenRelationship = value)}
                    bind:patientName={() => patientName, (value) => (chosenName = value)}
                    error={relationshipError}
                  />
                {:else if activeStep?.id === "path"}
                  <PathChoice
                    bind:path={() => path, choosePath}
                    {voice}
                    migrationPlanned={plannedProducts(guidePlan.accepted, "migration").length > 0}
                  />
                {:else if activeStep?.id === "units"}
                  <UnitsAndTimezone
                    bind:units={() => units, (value) => (chosenUnits = value)}
                    bind:timezone={() => timezone, (value) => (chosenTimezone = value)}
                    timezoneDetected={
                      chosenTimezone === undefined && !!unitsAnswer && !unitsAnswer.timezone
                    }
                    reading={readingUnits}
                    nightscout={unitsAnswer?.nightscout}
                    nightscoutUnavailable={unitsAnswer?.nightscoutUnavailable}
                    {voice}
                    error={unitsError}
                  />
                {:else if activeStep?.id === "connect"}
                  <NightscoutConnect
                    onComplete={() => {
                      nightscoutConnected = true;
                      migrationStartError = undefined;
                      handleNext();
                    }}
                  />
                {:else if activeStep?.id === "cgm"}
                  <div class="@container flex flex-col gap-8 px-4 py-8">
                    <div class="flex flex-col items-center gap-4 text-center">
                      <h1
                        class="font-brand font-hairline leading-tight tracking-tight text-3xl @lg:text-4xl @min-[40rem]:text-5xl"
                      >
                        Connect a <em class="not-italic font-light text-primary">data source</em>.
                      </h1>
                      <p class="max-w-140 text-base leading-relaxed text-muted-foreground">
                        {#if voice.kind === "self"}
                          Choose a cloud service or phone app to start sending your glucose and
                          treatment data to Nocturne. You can connect more later.
                        {:else if voice.kind === "named"}
                          Choose a cloud service or phone app to start sending {voice.name}'s
                          glucose and treatment data to Nocturne. You can connect more later.
                        {:else}
                          Choose a cloud service or phone app to start sending the glucose and
                          treatment data to Nocturne. You can connect more later.
                        {/if}
                      </p>
                    </div>
                    <DataSourceSelectionView
                      {connectors}
                      {uploaderApps}
                      dataSources={activeDataSources}
                      planned={new Set(planNow.marked)}
                      isLoading={servicesLoading}
                      loadError={null}
                      onSelectConnector={handleSelectConnector}
                      onSelectUploader={handleSelectUploader}
                      onSkip={goToFinish}
                      signInRequiredForApps={isHandedOffSession()}
                    />
                  </div>
                {:else if activeStep?.id === "sync"}
                  <div class="@container flex flex-col gap-8 px-4 py-8">
                    {#if selectedConnectorId}
                      <div class="flex flex-col items-center gap-4 text-center">
                        <h1
                          class="font-brand font-hairline leading-tight tracking-tight text-3xl @lg:text-4xl @min-[40rem]:text-5xl"
                        >
                          Configure your
                          <em class="not-italic font-light text-primary">connection</em>.
                        </h1>
                        <p class="max-w-140 text-base leading-relaxed text-muted-foreground">
                          {#if voice.kind === "self"}
                            Enter your credentials and we will start syncing your data.
                          {:else if voice.kind === "named"}
                            Enter the service's sign-in details and we will start syncing
                            {voice.name}'s data.
                          {:else}
                            Enter the service's sign-in details and we will start syncing the data.
                          {/if}
                        </p>
                      </div>
                      <ConnectorSetup
                        connectorId={selectedConnectorId}
                        variant="setup"
                        primaryAction="save-and-finish"
                        showToggle={false}
                        showDangerZone={false}
                        onComplete={handleConnectorSaved}
                        onCancel={handleBack}
                      />
                    {:else if selectedUploader}
                      <div class="flex flex-col items-center gap-4 text-center">
                        <h1
                          class="font-brand font-hairline leading-tight tracking-tight text-3xl @lg:text-4xl @min-[40rem]:text-5xl"
                        >
                          Set up the <em class="not-italic font-light text-primary">app</em>.
                        </h1>
                        <p class="max-w-140 text-base leading-relaxed text-muted-foreground">
                          Follow the steps below to connect the phone app to Nocturne.
                        </p>
                      </div>
                      <UploaderSetupView
                        app={selectedUploader}
                        setupResponse={uploaderSetupResponse}
                        onBack={handleBack}
                        onConnected={handleUploaderReceiving}
                        continueLabel="Continue to the last step"
                      />
                    {:else}
                      <p class="px-4 py-8 text-center text-muted-foreground">
                        No data source selected. Go back to choose one.
                      </p>
                    {/if}
                  </div>
                {:else if activeStep?.id === "import"}
                  {#key importAttempt}
                    <ImportProgress
                      jobId={migrationJobId}
                      startError={migrationStartError}
                      found={foundImport}
                      retryHere={nightscoutConnected}
                      onChangeSource={goToConnect}
                      {voice}
                      onProgressChange={(pct) => (importProgress = pct)}
                      onResult={(result) => (importResult = result)}
                      onSettled={() => (importSettled = true)}
                      onRecentReady={handleRecentDataReady}
                      onComplete={goToFinish}
                    />
                  {/key}
                {:else if activeStep?.id === "finish"}
                  <Finish
                    {path}
                    source={sourceResult ?? siteSource}
                    {importResult}
                    {voice}
                    hasPlan={ownsSite && guidePlan.accepted.size > 0}
                    onContinue={handleContinueToHub}
                    continueFailed={recordFailed}
                    onTakeTour={handleTakeTour}
                  />
                {/if}
              </div>

              {#if !setupRequired}
                <div
                  class="flex flex-wrap items-center justify-between gap-2 px-4 py-3 @xl/card:px-7 @xl/card:py-4.5 border-t bg-background @4xl/wizard:bg-muted/40 {importStopped
                    ? ''
                    : 'sticky bottom-0 z-10'} @4xl/wizard:static"
                >
                  <div class="empty:hidden">
                    {#if stepIndex > 0 && currentStep?.id !== "finish" && !importBlocking}
                      <Button variant="outline" onclick={handleBack}>
                        <ArrowLeft class="h-4 w-4" />
                        Back
                      </Button>
                    {/if}
                  </div>
                  <div class="ml-auto flex flex-wrap items-center justify-end gap-2">
                    {#if currentStep?.id === "finish"}
                      <Button onclick={handleContinueToHub}>
                        Continue
                        <ArrowRight class="h-4 w-4" />
                      </Button>
                    {:else if currentStep?.id === "import"}
                      {#if importSettled}
                        {#if nightscoutConnected && importStopped}
                          <Button variant="outline" onclick={retryImport} disabled={retryingImport}>
                            Try again
                          </Button>
                        {/if}
                        <Button onclick={handleNext}>
                          Continue
                          <ArrowRight class="h-4 w-4" />
                        </Button>
                      {/if}
                    {:else if currentStep?.id === "who"}
                      <Button variant="ghost" onclick={handleWhoForSkip}>Skip for now</Button>
                      <Button onclick={handleWhoForContinue}>
                        Continue
                        <ArrowRight class="h-4 w-4" />
                      </Button>
                    {:else if currentStep?.id === "units"}
                      <Button
                        variant="ghost"
                        onclick={handleUnitsLeave}
                        disabled={unitsSaving || (!!units && !timezone)}
                      >
                        Skip for now
                      </Button>

                      <Button
                        onclick={handleUnitsLeave}
                        disabled={unitsSaving || !units || !timezone}
                      >
                        Continue
                        <ArrowRight class="h-4 w-4" />
                      </Button>
                    {:else if currentStep?.id === "path"}
                      <Button onclick={handleNext}>
                        Continue
                        <ArrowRight class="h-4 w-4" />
                      </Button>
                    {:else if currentStep?.id !== "cgm"}
                      <Button variant="ghost" onclick={handleNext}>Skip for now</Button>
                      {#if currentStep?.id !== "sync" && currentStep?.id !== "connect"}
                        <Button onclick={handleNext}>
                          Continue
                          <ArrowRight class="h-4 w-4" />
                        </Button>
                      {/if}
                    {/if}
                  </div>
                </div>
              {/if}
            </section>
          </div>
        </div>
      </PlanQuestion>
    </div>
  {/if}
</SetupChrome>
