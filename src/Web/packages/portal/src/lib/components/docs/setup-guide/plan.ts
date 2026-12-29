import {
  matrix as pinnedMatrix,
  type Matrix,
  type AlgorithmId,
  type OwnAutomation,
  type PumpAccount,
  type PumpId,
  type SensorId,
} from "./matrix.js";
import {
  AUTOMATION_ACCOUNT,
  PRODUCTS,
  PUMP_ACCOUNT,
  SENSOR_ACCOUNT,
  SYSTEM_PRODUCTS,
  UNLISTED_SYSTEMS,
  isOwnAutomation,
  product,
  type DataKind,
  type LimitId,
  type NeedId,
  type ProductId,
  type StepId,
  type UnlistedSystem,
} from "./products.js";

/** What runs the pump. `by-hand` is a pump that no automation runs. */
export type SystemId = AlgorithmId | UnlistedSystem | OwnAutomation | "by-hand";

export interface Selections {
  start: "new" | "nightscout";
  hosting?: "hosted" | "self-hosted";
  sensor?: SensorId;
  pump?: PumpId;
  /** Ignored when the pump does not offer it, so that a changed pump asks again. */
  system?: SystemId;
  products?: readonly ProductId[];
  /** Follower apps of the matrix, by their id there. */
  followerApps?: readonly string[];
}

export type Question = "hosting" | "sensor" | "system" | "sensor-app";

export type ChapterId =
  | "site"
  | "import"
  | "side-by-side"
  | "glucose"
  | "insulin"
  | "server"
  | "more-data"
  | "followers"
  | "alerts"
  | "turn-off-nightscout";

/**
 * - `covered`: a chapter before it already brings this data.
 * - `needs-answer`: `ask` names the question.
 * - `not-yet`: Nocturne has no way, or it is too early (`waitsFor`).
 */
export type ChapterStatus = "to-do" | "covered" | "needs-answer" | "not-yet";

export interface PlanStep {
  readonly id: StepId;
  readonly product?: ProductId;
  readonly followerApp?: string;
}

export interface Chapter {
  readonly id: ChapterId;
  readonly status: ChapterStatus;
  readonly steps: readonly PlanStep[];
  readonly needs: readonly NeedId[];
  readonly limits: readonly LimitId[];
  /** Selected products that have no way yet. */
  readonly notYet: readonly ProductId[];
  readonly coveredBy?: ProductId;
  readonly ask?: Question;
  /** Other ways to the same data. Do not set up two. */
  readonly alternatives: readonly ProductId[];
  /** The accounts that the maker's app of the pump sends to, when the matrix has them. */
  readonly pumpAccounts: readonly PumpAccount[];
  readonly waitsFor: readonly ("glucose" | "late-glucose" | "insulin" | "followers" | "alerts")[];
  /** The person can stop before it, because glucose shows in Nocturne. */
  readonly optional: boolean;
}

export interface Plan {
  readonly chapters: readonly Chapter[];
  /** When this chapter is complete, glucose shows in Nocturne. Null when no chapter gets that far. */
  readonly safeToStopAfter: ChapterId | null;
  /** Selections whose data another selection already brings. */
  readonly covered: readonly {
    readonly what: ProductId | "sensor" | "pump";
    readonly by: ProductId;
  }[];
  /** Shown with every plan, whatever the answers are. */
  readonly reminders: readonly ["keep-device-alarms"];
}

export interface SystemOption {
  readonly id: SystemId;
  /** Missing for `by-hand`, whose text is the guide's own. */
  readonly name?: string;
  readonly kind: "open-source" | "own-automation" | "unlisted" | "by-hand";
  readonly status?: "yes" | "partial";
  readonly note?: string;
  readonly docs?: string;
}

/** The answers to "What runs your pump?", for the pump of the question before it. */
export function systemOptions(pump: PumpId, matrix: Matrix = pinnedMatrix): SystemOption[] {
  return [
    ...matrix
      .ownAutomationsOf(pump)
      .filter(isOwnAutomation)
      .map((name) => ({
        id: name,
        name,
        kind: "own-automation" as const,
      })),
    ...matrix.systemsFor(pump).map(({ id, name, status, note, docs }) => ({
      id,
      name,
      kind: "open-source" as const,
      status,
      note,
      docs,
    })),
    // The matrix does not say which pumps these run. A pump that no open-source system runs is out.
    ...(matrix.systemsFor(pump).length > 0 ? UNLISTED_SYSTEMS : []).map((id) => ({
      id,
      name: product(id).name,
      kind: "unlisted" as const,
    })),
    { id: "by-hand", kind: "by-hand" },
  ];
}

function isOpenSource(system: SystemId): system is AlgorithmId {
  return system in SYSTEM_PRODUCTS;
}

function isUnlisted(system: SystemId): system is UnlistedSystem {
  return UNLISTED_SYSTEMS.some((id) => id === system);
}

/** What brings the data of a pump to Nocturne. It follows from the system, and not from the pump. */
function productOfSystem(pump: PumpId, system: SystemId): ProductId | null {
  if (system === "by-hand") return PUMP_ACCOUNT[pump];
  if (isOpenSource(system)) return SYSTEM_PRODUCTS[system];
  if (isUnlisted(system)) return system;
  return AUTOMATION_ACCOUNT[system];
}

interface Path {
  readonly by: ProductId | null;
  readonly alternatives: readonly ProductId[];
}

/** One path for one kind of data: the first live candidate, else the first late one. */
function onePath(kind: DataKind, candidates: readonly ProductId[]): Path {
  const able = candidates.filter((id) => product(id).carries.includes(kind));
  const by = able.find((id) => !product(id).late) ?? able[0] ?? null;
  return { by, alternatives: able.filter((id) => id !== by) };
}

const unique = <T>(items: readonly T[]): T[] => [...new Set(items)];

const stepsOf = (id: ProductId): PlanStep[] =>
  product(id).steps.map((step) => ({ id: step, product: id }));

const plain = (...ids: StepId[]): PlanStep[] => ids.map((id) => ({ id }));

type Draft = Pick<Chapter, "id"> & Partial<Omit<Chapter, "id" | "optional">>;

/** A chapter of selected products. One without a way is named in `notYet` and has no steps. */
function chapterOf(
  id: ChapterId,
  products: readonly ProductId[],
  rest: Omit<Draft, "id"> = {}
): Draft {
  const ready = products.filter((p) => product(p).support !== "not-yet");
  const steps = [...ready.flatMap(stepsOf), ...(rest.steps ?? [])];
  return {
    ...rest,
    id,
    status: rest.status ?? (steps.length > 0 ? "to-do" : "not-yet"),
    steps,
    needs: unique(ready.flatMap((p) => product(p).needs)),
    limits: unique(ready.flatMap((p) => product(p).limits)),
    notYet: products.filter((p) => !ready.includes(p)),
  };
}

export function planFor(selections: Selections, matrix: Matrix = pinnedMatrix): Plan {
  const { start, hosting, sensor, pump } = selections;
  const fromNightscout = start === "nightscout";

  const selected = unique(selections.products ?? []);
  const inUse = unique(selected.map((id) => product(id).leadsTo ?? id)).filter(
    // Its own chapter connects it.
    (id) => !(fromNightscout && id === "nightscout")
  );
  const retired = selected.filter((id) => product(id).leadsTo !== undefined);
  const withRole = (...roles: string[]) => inUse.filter((id) => roles.includes(product(id).role));

  const system =
    pump && systemOptions(pump, matrix).some((option) => option.id === selections.system)
      ? selections.system
      : undefined;
  const ofSystem = pump && system ? productOfSystem(pump, system) : null;
  const ofSensor = sensor ? SENSOR_ACCOUNT[sensor] : null;

  const candidates = unique(
    [ofSystem, ...withRole("app"), ofSensor, ...withRole("account")].filter((id) => id !== null)
  );
  // The maker's account of a pump has only the glucose of the sensors that the pump reads. A late one
  // that the person uses can collect from other makers too.
  const pumpHasGlucose =
    !pump ||
    !sensor ||
    !ofSystem ||
    product(ofSystem).role !== "account" ||
    ofSystem === ofSensor ||
    matrix.pumpReads(pump, sensor);
  const glucose = onePath(
    "glucose",
    candidates.filter(
      (id) => pumpHasGlucose || id !== ofSystem || (selected.includes(id) && product(id).late)
    )
  );
  const insulin = onePath("insulin", candidates);
  const carbs = onePath("carbs", candidates);
  const lateGlucose = glucose.by !== null && product(glucose.by).late;

  // The apps that show this sensor and can send to Nocturne, for a sensor with no account to read.
  const sensorApps = sensor
    ? PRODUCTS.filter(
        ({ id, role }) => role === "app" && matrix.sensorApps(sensor).includes(id)
      ).map(({ id }) => id)
    : [];

  function glucoseChapter(): Draft {
    const id = "glucose";
    const noLivePath = glucose.by === null || lateGlucose;
    const late = glucose.by === null ? [] : [glucose.by, ...glucose.alternatives];
    if (noLivePath && !sensor) {
      return { id, status: "needs-answer", ask: "sensor", alternatives: late };
    }
    if (noLivePath && sensorApps.length > 0) {
      const alternatives = [...sensorApps, ...late];
      return { id, status: "needs-answer", ask: "sensor-app", alternatives };
    }
    if (glucose.by === null) return { id, status: "not-yet" };
    const backfill = glucose.by === "glooko" ? plain("turn-on-cgm-backfill") : [];
    return chapterOf(id, [glucose.by], {
      alternatives: glucose.alternatives,
      steps: [...backfill, ...plain("check-glucose")],
    });
  }

  const glucoseDraft = glucoseChapter();
  // A chapter that still asks sets up nothing, so it covers nothing either.
  const glucoseBy = glucoseDraft.status === "to-do" ? glucose.by : null;

  function insulinChapter(): Draft | null {
    const id = "insulin";
    const others = unique([insulin.by, carbs.by].filter((p) => p !== null));
    const pumpAccounts = pump ? matrix.pumpAccounts(pump) : [];
    if (pump && !system) {
      return { id, status: "needs-answer", ask: "system", alternatives: others, pumpAccounts };
    }
    if (insulin.by === null && pump) return { id, status: "not-yet", pumpAccounts };
    if (others.length === 0) return null;

    const more = others.filter((p) => p !== glucoseBy);
    if (more.length === 0) return { id, status: "covered", coveredBy: others[0] };
    return chapterOf(id, more, {
      alternatives: unique([...insulin.alternatives, ...carbs.alternatives]).filter(
        (p) => !more.includes(p)
      ),
      pumpAccounts,
    });
  }

  function followersChapter(): Draft | null {
    const listed = matrix.followerApps().map(({ id }) => id);
    const views = withRole("view");
    const apps = (selections.followerApps ?? []).filter(
      (id) =>
        // An app that can also send, such as xDrip+, stays: here it follows.
        listed.includes(id) && !PRODUCTS.some((known) => known.id === id && known.role === "view")
    );
    const steps = apps.flatMap((followerApp) =>
      plain("create-read-token", "enter-site-in-app").map((step) => ({ ...step, followerApp }))
    );
    if (views.length + apps.length > 0) return chapterOf("followers", views, { steps });
    // Nobody named a follower, and a Nightscout site can still have some.
    return fromNightscout ? chapterOf("followers", ["member-account"]) : null;
  }

  const extras = withRole("extra");
  const alerts = withRole("alert");
  const ownerFirst = [...extras, ...alerts].filter((id) => product(id).ownerSetsUp);

  const site: Draft = hosting
    ? {
        id: "site",
        steps: plain(hosting === "hosted" ? "sign-up-provider" : "install-server", "open-site"),
      }
    : { id: "site", status: "needs-answer", ask: "hosting", steps: plain("choose-hosting") };
  const serverChapter: Draft | null =
    hosting === "self-hosted" && ownerFirst.length > 0
      ? {
          id: "server",
          steps: ownerFirst.map((id) => ({ id: "set-up-on-server", product: id })),
        }
      : null;
  const moreData = extras.length > 0 ? chapterOf("more-data", extras) : null;
  const alertsChapter: Draft = {
    ...chapterOf("alerts", alerts),
    status: "to-do",
    steps: [
      ...plain("keep-device-alarms", "make-alert-rule"),
      ...alerts.filter((id) => product(id).support !== "not-yet").flatMap(stepsOf),
      ...plain("test-rule"),
    ],
  };

  const insulinDraft = insulinChapter();
  const followersDraft = followersChapter();
  // An ending service is worth its history only, and that cannot wait for the rest of the plan.
  const importDraft: Draft | null =
    fromNightscout || retired.length > 0
      ? chapterOf("import", retired, {
          steps: fromNightscout ? plain("import-history", "compare-days") : [],
        })
      : null;

  const waitsFor = [
    ...(glucoseDraft.status === "to-do" ? [] : (["glucose"] as const)),
    ...(glucoseDraft.status === "to-do" && lateGlucose ? (["late-glucose"] as const) : []),
    ...(!insulinDraft || insulinDraft.status === "to-do" || insulinDraft.status === "covered"
      ? []
      : (["insulin"] as const)),
    ...(followersDraft?.notYet?.length ? (["followers"] as const) : []),
    ...(alertsChapter.notYet?.length ? (["alerts"] as const) : []),
  ];
  const turnOff: Draft = {
    id: "turn-off-nightscout",
    status: waitsFor.length > 0 ? "not-yet" : "to-do",
    waitsFor,
    steps:
      waitsFor.length > 0
        ? []
        : plain(
            "check-every-app",
            "check-alerts",
            "check-safe-to-disconnect",
            "turn-off-nightscout-connector",
            "export-nightscout",
            "stop-nightscout"
          ),
  };

  const drafts = (
    fromNightscout
      ? [
          site,
          importDraft,
          {
            id: "side-by-side",
            needs: product("nightscout").needs,
            steps: plain("connect-nightscout", "turn-on-write-back", "check-glucose"),
          },
          followersDraft,
          serverChapter,
          alertsChapter,
          glucoseDraft,
          insulinDraft,
          moreData,
          turnOff,
        ]
      : [
          site,
          importDraft,
          glucoseDraft,
          insulinDraft,
          serverChapter,
          moreData,
          followersDraft,
          alertsChapter,
        ]
  ).filter((draft): draft is Draft => draft !== null);

  const safeToStopAfter = fromNightscout
    ? "side-by-side"
    : glucoseDraft.status === "to-do"
      ? "glucose"
      : null;
  const stopIndex = drafts.findIndex(({ id }) => id === safeToStopAfter);

  const paths = [glucose.by, insulin.by, carbs.by];
  const covered: Plan["covered"][number][] = [];
  if (glucoseBy !== null && !lateGlucose) {
    if (sensor && ofSensor !== glucoseBy) covered.push({ what: "sensor", by: glucoseBy });
    if (pump && ofSystem === glucoseBy) covered.push({ what: "pump", by: glucoseBy });
  }
  for (const what of withRole("app", "account")) {
    const by = product(what).carries.includes("insulin") ? insulin.by : glucoseBy;
    if (by !== null && !paths.includes(what)) covered.push({ what, by });
  }

  return {
    chapters: drafts.map((draft, index) => ({
      status: "to-do",
      steps: [],
      needs: [],
      limits: [],
      notYet: [],
      alternatives: [],
      pumpAccounts: [],
      waitsFor: [],
      ...draft,
      optional: stopIndex >= 0 && index > stopIndex,
    })),
    safeToStopAfter,
    covered,
    reminders: ["keep-device-alarms"],
  };
}
