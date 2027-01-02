import {
  installSteps,
  suggestedGuide,
  type SharedGuideId,
  type InstallPlaceId,
} from "../install/guide-ids.js";
import type { ChapterId } from "./ids.js";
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
  ONE_BATCH,
  PRODUCTS,
  PUMP_ACCOUNT,
  SENSOR_ACCOUNT,
  SYSTEM_PRODUCTS,
  UNLISTED_SYSTEMS,
  isOwnAutomation,
  isUnlistedSystem,
  product,
  type LimitId,
  type NeedId,
  type ProductId,
  type StepKind,
  type UnlistedSystem,
} from "./products.js";
import { CONNECTOR_SOURCES } from "@nocturne/api-client/data-sources";
import { coveredBy, onePath, type DataKind } from "@nocturne/app/constants/setup-sources";

/** What runs the pump. `by-hand` is a pump that no automation runs. */
export type SystemId = AlgorithmId | UnlistedSystem | OwnAutomation | "by-hand";

export interface Selections {
  start: "new" | "nightscout";
  /** The person turned the connection of Nightscout off, so Nocturne gets nothing from it. */
  nightscoutIsOff?: boolean;
  /** The person has a Nocturne site, so its first-run setup is behind them. */
  hasSite?: boolean;
  hosting?: "hosted" | "self-hosted";
  /** Where a self-hosted site will run. */
  server?: InstallPlaceId;
  /** The domain of the site is not from DuckDNS. Missing while the person has none. */
  ownDomain?: boolean;
  /** The person sets it up for someone else, who then owns the site and chooses its alerts. */
  handOver?: boolean;
  /** The alerts are about someone else, so Nocturne wants a channel that works while it is closed. */
  caregiver?: boolean;
  /** Missing means not answered, and "none" that only a meter measures glucose. */
  sensor?: SensorId | "none";
  /** Only a receiver or a reader shows the readings, so nothing sends them to an account. */
  noApp?: boolean;
  /** Missing means not answered, and "none" that there is no pump. */
  pump?: PumpId | "none";
  /** The person has a pump, also before they say which one. */
  usesPump?: boolean;
  /** Ignored when the pump does not offer it, so that a changed pump asks again. */
  system?: SystemId;
  /**
   * The questions whose answer is an app for another phone. Until the person answers again, the
   * glucose waits: another source in its place would be a choice that nobody made.
   */
  unfit?: readonly Extract<Question, "app" | "system">[];
  /** The selected ways to look at the glucose that are for another phone. */
  unfitViews?: readonly ProductId[];
  products?: readonly ProductId[];
  /** What the person uses beside all of this. */
  more?: readonly ProductId[];
  /** Follower apps of the matrix, by their id there. */
  followerApps?: readonly string[];
}

export type Question = "hosting" | "sensor" | "app" | "pump" | "system";

export type { ChapterId };

/**
 * - `covered`: another chapter already brings this data.
 * - `needs-answer`: `asks` names the questions.
 * - `not-yet`: Nocturne has no way, or it is too early (`waitsFor`).
 *
 * A chapter can have steps with any status: without a known sensor, "get-ready" still installs an
 * own server.
 */
export type ChapterStatus = "to-do" | "covered" | "needs-answer" | "not-yet";

export interface PlanStep {
  /**
   * Names what the step is about, so that a finished step stays with its product: after a changed
   * answer, the step of the new product has another id. Store what is done by this id.
   */
  readonly id: string;
  readonly kind: StepKind;
  readonly product?: ProductId;
  /** Whose accounts the step makes, when the answers say it. */
  readonly accounts?: readonly ProductId[];
  readonly followerApp?: string;
  /** What to prepare, for a `prepare` step. */
  readonly need?: NeedId;
  /**
   * What another source of the plan brings, so that this one must not: a dose that comes two ways
   * can count two times.
   */
  readonly leavesOff?: readonly {
    readonly kind: DataKind;
    readonly by: ProductId;
    /** The first account with it brings it after Nightscout. */
    readonly untilNightscoutIsOff?: true;
  }[];
  /** What the next steps connect. Until then, Nocturne gets no doses. */
  readonly before?: ProductId;
  /** What the first account with it left off for Nightscout, and brings after it. */
  readonly turnsOn?: readonly {
    readonly product: ProductId;
    readonly kinds: readonly DataKind[];
    /** What still comes from another source. */
    readonly staysOff: readonly DataKind[];
  }[];
  /** The section of an installation guide that has the text of the step. */
  readonly install?: {
    readonly guide: SharedGuideId;
    readonly section: string;
    /** The domain is not from DuckDNS, so the person makes its records. */
    readonly ownDomain: boolean;
  };
}

export interface Chapter {
  /** Nightscout was off and comes back, so the account that took its place waits again. */
  readonly nightscoutComesBack?: true;
  readonly id: ChapterId;
  readonly status: ChapterStatus;
  readonly steps: readonly PlanStep[];
  readonly needs: readonly NeedId[];
  readonly limits: readonly LimitId[];
  /** Selected products that have no way yet. */
  readonly notYet: readonly ProductId[];
  readonly coveredBy?: ProductId;
  readonly asks: readonly Question[];
  /** Selected accounts that have no steps until `asks` has its answers. */
  readonly waiting: readonly ProductId[];
  /** Other ways to the same data. Do not set up two. */
  readonly alternatives: readonly ProductId[];
  /** The accounts that the maker's app of the pump sends to, when the matrix has them. */
  readonly pumpAccounts: readonly PumpAccount[];
  readonly waitsFor: readonly (
    | "glucose"
    | "late-glucose"
    | "insulin"
    | "followers"
    | "alerts"
    | "new-owner"
  )[];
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
  /** Accounts that have no steps, because they can only bring a second time what others bring. */
  readonly leftOut: readonly {
    readonly what: ProductId;
    readonly by: readonly ProductId[];
    /** The one of them that has the doses. */
    readonly doses: ProductId;
    /** Nightscout had the glucose, it is off, and no other source has it. */
    readonly lacksGlucose?: true;
    /** The part that turns Nightscout off connects it. */
    readonly later: boolean;
  }[];
  /** The person turned its connection off, so nothing comes from there. */
  readonly nightscoutIsOff?: true;
  /** Who brings the insulin and the glucose now, also an account beside the main plan. */
  readonly dosesBy?: ProductId;
  readonly glucoseBy?: ProductId;
  /** The account beside the main plan that brings it after Nightscout. */
  readonly dosesAfterNightscout?: ProductId;
  /** Who brings the glucose of the sensor and the insulin of the pump, when Nightscout does not. */
  readonly sources: { readonly glucose?: ProductId; readonly insulin?: ProductId };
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
  /** The person selected it, and no source says that it runs this pump. */
  readonly withoutSource?: boolean;
}

/**
 * The answers to "What runs your pump?", for the pump of the question before it. An app that the
 * person selected in an older guide stays without a source: a gap there is not a no.
 */
export function systemOptions(
  pump: PumpId,
  matrix: Matrix = pinnedMatrix,
  selected: readonly string[] = []
): SystemOption[] {
  const open = matrix.systemsFor(pump);
  const unlisted = Object.entries(UNLISTED_SYSTEMS).flatMap(([id, pumps]) => {
    if (!isUnlistedSystem(id)) return [];
    const runs = pumps.some((known) => known === pump);
    // A pump that no open-source system runs was never offered with one.
    if (!runs && !(open.length > 0 && selected.includes(id))) return [];
    return [{ id, name: product(id).name, kind: "unlisted" as const, withoutSource: !runs }];
  });
  return [
    ...matrix
      .ownAutomationsOf(pump)
      .filter(isOwnAutomation)
      .map((name) => ({
        id: name,
        name,
        kind: "own-automation" as const,
      })),
    ...open.map(({ id, name, status, note, docs }) => ({
      id,
      name,
      kind: "open-source" as const,
      status,
      note,
      docs,
    })),
    ...unlisted,
    { id: "by-hand", kind: "by-hand" },
  ];
}

export function isOpenSource(system: SystemId): system is AlgorithmId {
  return system in SYSTEM_PRODUCTS;
}

/** What brings the data of a pump to Nocturne. It follows from the system, and not from the pump. */
export function productOfSystem(pump: PumpId, system: SystemId): ProductId | null {
  if (system === "by-hand") return PUMP_ACCOUNT[pump];
  if (isOpenSource(system)) return SYSTEM_PRODUCTS[system];
  if (isUnlistedSystem(system)) return system;
  return AUTOMATION_ACCOUNT[system];
}

const unique = <T>(items: readonly T[]): T[] => [...new Set(items)];

/**
 * `about` is every product and device that the step is about. Without one it is about Nocturne
 * itself.
 */
function step(
  kind: StepKind,
  about: readonly string[] = [],
  rest: Omit<PlanStep, "id" | "kind"> = {}
): PlanStep {
  const owner = about.length > 0 ? unique(about).sort().join("+") : "nocturne";
  // With something else to leave off, a finished step is open again. The last part turns on what the
  // first account left off for Nightscout, so a source that brings it later opens the step too.
  const off = rest.leavesOff
    ?.map(({ kind, untilNightscoutIsOff }) => (untilNightscoutIsOff ? `${kind}-nightscout` : kind))
    .join("+");
  const more = [rest.need, off].filter(Boolean);
  return { ...rest, id: [owner, kind, ...more].join("/"), kind };
}

// A device and a follower app can have the id of a product.
const ofApp = (id: string) => `app.${id}`;
const ofDevice = (kind: "sensor" | "pump", id: string) => `${kind}.${id}`;

/** One step invites all of these people. */
const ACCOUNTS: readonly ProductId[] = ["member-account", "school-account"];

/** The products of the answers that a step sets up. */
export const setUpBy = ({ product: id, accounts }: PlanStep): readonly ProductId[] =>
  accounts ?? (id ? [id] : []);

const stepsOf = (id: ProductId): PlanStep[] =>
  product(id).steps.map((kind) => step(kind, [id], { product: id }));

/** The step after which Nightscout sends nothing more to Nocturne. */
export const NIGHTSCOUT_OFF = "nightscout/turn-off-nightscout-connector";
export const NIGHTSCOUT_STOPPED = "nightscout/stop-nightscout";

/** It turns the connection of Nightscout on, also after the person turned it off. */
export const connectsNightscout = ({ kind }: PlanStep) =>
  kind === "connect-nightscout" || kind === "connect-nightscout-in-setup";

const isTreatment = (kind: DataKind) => kind !== "glucose";

const sendsMore = (id: ProductId): number =>
  CONNECTOR_SOURCES.find((source) => source.id === id)?.dataTypes.length ?? 0;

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
  const { start, hosting, hasSite = false, handOver = false, caregiver = false } = selections;
  const onlyMeter = selections.sensor === "none";
  const sensor = selections.sensor === "none" ? undefined : selections.sensor;
  const pumpIsOpen = selections.pump === undefined;
  const pump = selections.pump === "none" ? undefined : selections.pump;
  const fromNightscout = start === "nightscout";
  const nightscoutSends = fromNightscout && !selections.nightscoutIsOff;

  const selected = unique(selections.products ?? []);
  const inUse = unique(selected.map((id) => product(id).leadsTo ?? id)).filter(
    // Its own chapter connects it.
    (id) => !(fromNightscout && id === "nightscout")
  );
  const retired = selected.filter((id) => product(id).leadsTo !== undefined);
  const withRole = (...roles: string[]) => inUse.filter((id) => roles.includes(product(id).role));

  const asked = selections.system;
  const system =
    pump && asked && systemOptions(pump, matrix, [asked]).some(({ id }) => id === asked)
      ? asked
      : undefined;
  const ofSystem = pump && system ? productOfSystem(pump, system) : null;
  const ofSensor = sensor ? SENSOR_ACCOUNT[sensor] : null;

  const apps = withRole("app");
  const noApp = selections.noApp === true;
  // An app that sends the readings has the place of the account of the sensor, also for insulin.
  const sensorAccount =
    noApp || apps.some((id) => product(id).carries.includes("glucose")) ? null : ofSensor;
  const candidates = unique(
    [ofSystem, ...apps, sensorAccount, ...withRole("account")].filter((id) => id !== null)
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
  // Without a sensor, no account and no app has glucose, whatever it can carry.
  const glucose = onePath(
    "glucose",
    candidates.filter(
      (id) =>
        !onlyMeter &&
        // The account can still have the data of the pump.
        !(noApp && id === ofSensor) &&
        (pumpHasGlucose || id !== ofSystem || (selected.includes(id) && product(id).late))
    )
  );
  const insulin = onePath("insulin", candidates);
  const carbs = onePath("carbs", candidates);
  // What runs the pump can bring the glucose, whatever reads the sensor.
  const unfit = (selections.unfit ?? []).filter(
    (asks) => asks === "system" || ofSystem === null || glucose.by !== ofSystem
  );
  const lateGlucose = glucose.by !== null && product(glucose.by).late;

  const devices = [
    ...(sensor ? [ofDevice("sensor", sensor)] : []),
    ...(pump ? [ofDevice("pump", pump)] : []),
  ];

  /**
   * The way that glucose takes, with the steps for a person who has a site. A meter has none: a
   * person enters its values.
   */
  function glucoseChapter(): Draft | null {
    const id = "glucose";
    if (onlyMeter) return null;
    if (unfit.length > 0) return { id, status: "needs-answer", asks: unfit };
    const noLivePath = glucose.by === null || lateGlucose;
    const late = glucose.by === null ? [] : [glucose.by, ...glucose.alternatives];
    if (noLivePath && !sensor) {
      return { id, status: "needs-answer", asks: ["sensor"], alternatives: late };
    }
    if (glucose.by === null) return { id, status: "not-yet", waitsFor: ["glucose"] };
    return chapterOf(id, [glucose.by], { alternatives: glucose.alternatives });
  }

  const glucoseDraft = glucoseChapter();
  // A chapter that still asks sets up nothing, so it covers nothing either.
  const glucoseBy = glucoseDraft?.status === "to-do" ? glucose.by : null;
  const backfill =
    glucoseBy === "glooko"
      ? [step("turn-on-cgm-backfill", [glucoseBy], { product: glucoseBy })]
      : [];

  function insulinChapter(): Draft | null {
    const id = "insulin";
    const others = unique([insulin.by, carbs.by].filter((p) => p !== null));
    const pumpAccounts = pump ? matrix.pumpAccounts(pump) : [];
    if (pump && !system) {
      return { id, status: "needs-answer", asks: ["system"], alternatives: others, pumpAccounts };
    }
    if (insulin.by === null && pump) return { id, status: "not-yet", pumpAccounts };
    if (others.length === 0) {
      return fromNightscout && pumpIsOpen ? { id, status: "needs-answer", asks: ["pump"] } : null;
    }

    const more = others.filter((p) => p !== glucoseBy);
    if (more.length === 0) return { id, status: "covered", coveredBy: others[0] };
    return chapterOf(id, more, {
      alternatives: unique([...insulin.alternatives, ...carbs.alternatives]).filter(
        (p) => !more.includes(p)
      ),
      pumpAccounts,
    });
  }

  const accounts = inUse.filter((id) => ACCOUNTS.includes(id));
  const views = unique(
    withRole("view").map((id) => (accounts.includes(id) ? "member-account" : id))
  );
  const listedApps = matrix.followerApps().map(({ id }) => id);
  const followerApps = (selections.followerApps ?? []).filter(
    (id) =>
      // An app that can also send, such as xDrip+, stays: here it follows.
      listedApps.includes(id) && !PRODUCTS.some((known) => known.id === id && known.role === "view")
  );

  // A way that does not fit the phone can still read Nightscout.
  const followers = [...views, ...(selections.unfitViews ?? []), ...followerApps.map(ofApp)];

  function followersChapter(): Draft | null {
    const steps = followerApps.flatMap((followerApp) =>
      (["create-read-token", "enter-site-in-app"] as const).map((kind) =>
        step(kind, [ofApp(followerApp)], { followerApp })
      )
    );
    if (handOver) steps.push(step("hand-over"));
    if (views.length + steps.length > 0) {
      const draft = chapterOf("followers", views, { steps });
      return {
        ...draft,
        steps: draft.steps?.map((s) => (s.product === "member-account" ? { ...s, accounts } : s)),
      };
    }
    // Nobody named a follower, and a Nightscout site can still have some.
    return fromNightscout ? chapterOf("followers", ["member-account"]) : null;
  }

  const more = unique(selections.more ?? []).filter((id) => !inUse.includes(id));
  const extras = [...withRole("extra"), ...more.filter((id) => product(id).role === "extra")];
  const alerts = withRole("alert");
  const ownerFirst = [...extras, ...alerts].filter((id) => product(id).ownerSetsUp);

  const insulinDraft = insulinChapter();
  const followersDraft = followersChapter();

  /** The first source of each kind of data. What a person adds comes after the other parts. */
  const brings = new Map<DataKind, ProductId>();
  for (const [kind, by] of [
    ["glucose", glucoseBy],
    ["insulin", insulin.by],
    ["carbs", carbs.by],
  ] as const) {
    // Nightscout has the data of each of them, and its connection stays on until the last part.
    const from = by ?? (fromNightscout ? "nightscout" : null);
    if (from !== null) brings.set(kind, from);
  }
  const moreApps = more.filter((id) => product(id).role === "app");
  // The first account brings what no other source has, so the one that sends the most comes first.
  const moreAccounts = more
    .filter((id) => product(id).role === "account")
    .sort((a, b) => sendsMore(b) - sendsMore(a));
  // The plan can have a way for the glucose and still ask for a better one, or for what runs the pump.
  // Until then, nobody knows what the others must leave off.
  const openGlucose = glucose.by !== null && glucoseBy === null ? (glucoseDraft?.asks ?? []) : [];
  const moreAsks = unique<Question>([
    ...(moreAccounts.length > 0 || (moreApps.length > 0 && !nightscoutSends) ? openGlucose : []),
    ...(moreAccounts.length > 0 && selections.usesPump && !pump ? (["pump"] as const) : []),
    ...(moreAccounts.length > 0 && pump && !system ? (["system"] as const) : []),
  ]);
  /** Who already has the glucose of an app. Nightscout has it until that app moves. */
  const glucoseFrom = glucoseBy ?? (nightscoutSends ? "nightscout" : undefined);
  const [connectedApp] = glucoseFrom || openGlucose.length > 0 ? [] : moreApps;
  if (connectedApp) brings.set("glucose", connectedApp);

  /** What an account takes over from Nightscout. */
  const taken = new Set<DataKind>();
  const leftOut: Plan["leftOut"][number][] = [];
  let dosesAfterNightscout: ProductId | undefined;
  let afterNightscout: { id: ProductId; steps: PlanStep[] } | undefined;

  /** What `id` must not bring, and who does. */
  function othersBring(id: ProductId): NonNullable<PlanStep["leavesOff"]> {
    const others = product(id).carries.flatMap((kind) => {
      const by = brings.get(kind);
      return by ? [{ kind, by }] : [];
    });
    const treatment = others.find(({ kind }) => isTreatment(kind));
    if (!treatment || !ONE_BATCH.includes(id)) return others;
    const missing = product(id).carries.filter(
      (kind) => isTreatment(kind) && !others.some((other) => other.kind === kind)
    );
    return [...others, ...missing.map((kind) => ({ kind, by: treatment.by }))];
  }

  const stepsWithout = (
    id: ProductId,
    leavesOff: NonNullable<PlanStep["leavesOff"]>,
    about: readonly string[] = [id]
  ) =>
    product(id).steps.map((kind) =>
      step(kind, about, {
        product: id,
        ...(kind === "enter-account" && leavesOff.length > 0 ? { leavesOff } : {}),
      })
    );

  function stepsOfAccount(id: ProductId): PlanStep[] {
    const { carries } = product(id);
    const others = othersBring(id);
    const isFromNightscout = ({ kind, by }: (typeof others)[number]) =>
      by === "nightscout" && !taken.has(kind);
    if (ONE_BATCH.includes(id) && others.length === carries.length) {
      const treatments = others.filter(({ kind }) => isTreatment(kind));
      const waits = treatments.every(isFromNightscout);
      if (waits) {
        for (const { kind } of others) taken.add(kind);
        dosesAfterNightscout = id;
        // Another id than without Nightscout: a person who adds Nightscout later turns it off first.
        const rest = others.filter(({ by }) => by !== "nightscout");
        afterNightscout = { id, steps: stepsWithout(id, rest, [id, "nightscout"]) };
      }
      leftOut.push({
        what: id,
        by: unique(others.map(({ by }) => by)),
        doses: treatments[0].by,
        later: waits,
      });
      return [];
    }
    for (const kind of carries) {
      if (!others.some((other) => other.kind === kind)) brings.set(kind, id);
    }
    return stepsWithout(
      id,
      others.map((other) => {
        if (!isFromNightscout(other)) return other;
        taken.add(other.kind);
        if (other.kind === "insulin") dosesAfterNightscout = id;
        return { ...other, untilNightscoutIsOff: true as const };
      })
    );
  }

  function moreDataChapter(): Draft | null {
    const accounts = (moreAsks.length > 0 ? [] : moreAccounts)
      .map((id) => ({ id, steps: stepsOfAccount(id) }))
      .filter(({ steps }) => steps.length > 0);
    const connects = [
      ...(connectedApp ? [connectedApp] : []),
      ...accounts.map(({ id }) => id),
      ...extras,
    ];
    if (connects.length === 0 && moreAsks.length === 0) return null;
    return {
      ...chapterOf("more-data", connects),
      steps: connects.flatMap(
        (id) => accounts.find((account) => account.id === id)?.steps ?? stepsOf(id)
      ),
      ...(moreAsks.length > 0
        ? {
            status: "needs-answer",
            asks: moreAsks,
            waiting: [
              ...moreApps.filter((id) => id !== connectedApp && !glucoseFrom),
              ...moreAccounts,
            ],
          }
        : {}),
    };
  }

  const moreData = moreDataChapter();
  const turnsOn = (moreData?.steps ?? []).flatMap(({ product: id, leavesOff = [] }) => {
    const of = (later: boolean) =>
      leavesOff.filter((each) => (each.untilNightscoutIsOff ?? false) === later).map((e) => e.kind);
    const kinds = of(true);
    return id && kinds.length > 0 ? [{ product: id, kinds, staysOff: of(false) }] : [];
  });
  // A glucose rule reads the sensor only, so there is none to make for a meter, or for a sensor that
  // Nocturne cannot read.
  const noGlucoseAlerts: LimitId[] =
    onlyMeter || (!nightscoutSends && glucoseDraft?.status === "not-yet")
      ? ["no-glucose-alerts"]
      : [];
  const liveAlerts = alerts.filter((id) => product(id).support !== "not-yet");
  const makesRules = !handOver && noGlucoseAlerts.length === 0;
  const [firstAlert, ...moreAlerts] = makesRules ? liveAlerts : [];
  // A provider decides itself how its bot sends.
  const onRelay = liveAlerts.find((id) => product(id).relay && hosting !== "hosted");
  /** Each place has its own test, so that one more place keeps the tests of the others. */
  const stepsOfAlert = (id: ProductId) => [
    // Nocturne wants this channel in the rule before it takes one on the relay.
    ...(id === onRelay ? [step("add-channel-without-relay", [id], { product: id })] : []),
    ...stepsOf(id),
  ];
  const ofFirstAlert = firstAlert ? stepsOfAlert(firstAlert) : [];
  // The test alert of a caregiver goes to the chat app, so all that the app needs comes first.
  const beforeRule = (kind: StepKind) => caregiver && kind !== "add-channel";
  const mainAlerts = alerts.filter((id) => !moreAlerts.includes(id));
  const ofMainAlerts = chapterOf("alerts", mainAlerts);
  const alertsChapter: Draft = {
    ...ofMainAlerts,
    status: "to-do",
    limits: [...noGlucoseAlerts, ...(firstAlert ? (ofMainAlerts.limits ?? []) : [])],
    steps: [
      step("keep-device-alarms"),
      ...ofFirstAlert.filter(({ kind }) => beforeRule(kind)),
      ...(makesRules ? [step("make-alert-rule")] : []),
      ...ofFirstAlert.filter(({ kind }) => !beforeRule(kind)),
    ],
  };
  /** A part with the steps of every place is too long, and one more place would open it again. */
  const moreAlertsChapter: Draft | null =
    moreAlerts.length > 0
      ? { ...chapterOf("more-alerts", moreAlerts), steps: moreAlerts.flatMap(stepsOfAlert) }
      : null;

  function serverChapter(): Draft | null {
    if (ownerFirst.length === 0 || hosting === "hosted") return null;
    // Without a site, the chapter that creates it asks.
    if (!hosting)
      return hasSite ? { id: "server", status: "needs-answer", asks: ["hosting"] } : null;
    return {
      id: "server",
      steps: ownerFirst.map((id) => step("set-up-on-server", [id], { product: id })),
    };
  }

  // The first-run setup connects one source, and that is the first one to show glucose.
  const firstSource = fromNightscout ? "nightscout" : glucoseBy;

  function getReadyChapter(): Draft | null {
    const id = "get-ready";
    const server = suggestedGuide(selections.server);
    const ownServer =
      hosting === "self-hosted"
        ? installSteps(server, selections.ownDomain).map(({ kind, section }) =>
            // The domain stays when the person selects another server.
            step(kind, [kind === "get-domain" ? hosting : server], {
              install: { guide: server, section, ownDomain: selections.ownDomain === true },
            })
          )
        : [];
    if (firstSource === null) {
      const rest: Draft = { id, steps: ownServer };
      if (glucoseDraft?.status === "needs-answer") return { ...glucoseDraft, ...rest };
      // A sensor without a way has nothing to prepare. The first reading says that it waits.
      return ownServer.length > 0 ? rest : null;
    }
    const { needs, limits } = product(firstSource);
    const about = [firstSource, ...(fromNightscout ? [] : devices)];
    return {
      id,
      alternatives: fromNightscout ? [] : glucoseDraft?.alternatives,
      needs,
      limits,
      steps: [
        ...needs.map((need) => step("prepare", about, { product: firstSource, need })),
        ...ownServer,
      ],
    };
  }

  /** Nocturne's own first-run setup is one step, with its answers in the guide. */
  function siteChapter(): Draft {
    if (!hosting) return { id: "site", status: "needs-answer", asks: ["hosting"] };
    const create =
      hosting === "hosted"
        ? (["sign-up-provider", "open-site"] as const)
        : (["open-site"] as const);
    if (unfit.length > 0 && !fromNightscout) {
      // Only the source waits. The first person who opens a new server owns it, so that cannot wait.
      const steps = create.map((kind) => step(kind, [hosting]));
      return { id: "site", status: "needs-answer", asks: unfit, steps };
    }
    // Each site has its own first-run setup.
    const about = [firstSource ?? (onlyMeter ? "meter" : "nocturne"), hosting];
    const ofSource = firstSource ? { product: firstSource } : {};
    const setup = fromNightscout ? "connect-nightscout-in-setup" : "connect-in-setup";
    // The setup waits for the first data of an app, which the person connects on its phone.
    const onPhone =
      firstSource && product(firstSource).role === "app"
        ? [
            ...stepsOf(firstSource).filter(
              ({ kind }) => kind === "enter-site-in-app" || kind === "scan-code"
            ),
            step("finish-first-run", about, ofSource),
          ]
        : [];
    return {
      id: "site",
      needs: hosting === "hosted" ? ["own-device", "provider-account"] : ["own-device"],
      steps: [
        ...create.map((kind) => step(kind, [hosting])),
        step(firstSource ? setup : "skip-source-in-setup", about, ofSource),
        ...onPhone,
      ],
    };
  }

  /** The first reading came from Nightscout, and no other way brings the next one. */
  const lostGlucose =
    fromNightscout && !nightscoutSends && !onlyMeter && glucoseDraft?.status === "not-yet";

  function firstReadingChapter(): Draft {
    if (lostGlucose) return { id: "first-reading", status: "not-yet", waitsFor: ["glucose"] };
    if (firstSource === null) {
      if (onlyMeter) {
        return { id: "first-reading", steps: [step("enter-meter-value", ["meter"])] };
      }
      return glucoseDraft?.status === "needs-answer"
        ? { id: "first-reading", status: "needs-answer", asks: glucoseDraft.asks }
        : { id: "first-reading", status: "not-yet", waitsFor: ["glucose"] };
    }
    return {
      id: "first-reading",
      limits: product(firstSource).limits,
      steps: [
        ...(fromNightscout ? [] : backfill),
        step("check-glucose", [firstSource, ...(fromNightscout ? [] : devices)], {
          product: firstSource,
        }),
      ],
    };
  }

  const nightscoutStep = (kind: StepKind, ...about: string[]) =>
    step(kind, ["nightscout", ...about], { product: "nightscout" });

  function beforeFirstReading(): (Draft | null)[] {
    if (!hasSite) return [getReadyChapter(), siteChapter()];
    if (!fromNightscout) return [glucoseDraft];
    const steps = [nightscoutStep("connect-nightscout"), nightscoutStep("import-history")];
    return [{ id: "side-by-side", needs: product("nightscout").needs, steps }];
  }

  // Nightscout gets nothing new from a sender that moved, so whoever still reads it or gets its
  // alarms must be on Nocturne first.
  const stillOnNightscout = nightscoutSends
    ? [
        ...(alertsChapter.notYet?.length ? (["alerts"] as const) : []),
        ...(followersDraft?.notYet?.length ? (["followers"] as const) : []),
        // Only the new owner can set up the alerts that replace the ones of Nightscout.
        ...(handOver ? (["new-owner"] as const) : []),
      ]
    : [];

  function senderChapters(): Draft[] {
    const nobodyLeft = nightscoutStep("check-nobody-uses-nightscout", ...followers);
    const drafts = [
      ...(glucoseDraft
        ? [{ ...glucoseDraft, steps: [...(glucoseDraft.steps ?? []), ...backfill] }]
        : []),
      ...(insulinDraft ? [insulinDraft] : []),
    ];
    const first = drafts.find(({ status }) => status === "to-do");
    // The last chapter checks the alerts again, so this check is about the first app that moves.
    const moving = first?.steps?.flatMap((s) => s.product ?? []).slice(0, 1) ?? [];
    const alertsFirst =
      noGlucoseAlerts.length > 0 ? [] : [nightscoutStep("check-alerts", ...moving)];
    return drafts.map((draft) => {
      if (draft.status !== "to-do") return draft;
      if (stillOnNightscout.length > 0) {
        return { ...draft, status: "not-yet", waitsFor: stillOnNightscout, steps: [] };
      }
      const steps = draft.steps ?? [];
      const toCheck = unique(steps.flatMap((s) => s.product ?? [])).filter(
        (id) => !steps.some((s) => s.product === id && s.kind === "check-active")
      );
      return {
        ...draft,
        limits: unique([...(draft.limits ?? []), ...(draft === first ? noGlucoseAlerts : [])]),
        steps: [
          ...(draft === first ? [nobodyLeft, ...alertsFirst] : []),
          ...steps,
          ...toCheck.map((id) => step("check-active", [id], { product: id })),
        ],
      };
    });
  }

  function turnOffChapter(): Draft {
    const id = "turn-off-nightscout";
    const asks = unique([
      ...(glucoseDraft?.asks ?? []),
      ...(pumpIsOpen ? (["pump"] as const) : []),
      ...(insulinDraft?.asks ?? []),
    ]);
    const waitsFor = [
      ...(glucoseDraft?.status === "not-yet" ? (["glucose"] as const) : []),
      ...(glucoseBy !== null && lateGlucose ? (["late-glucose"] as const) : []),
      ...(insulinDraft?.status === "not-yet" ? (["insulin"] as const) : []),
      ...stillOnNightscout,
    ];
    // After it is off, nothing holds back what is left to do with Nightscout.
    if (nightscoutSends && asks.length > 0) return { id, status: "needs-answer", asks, waitsFor };
    if (nightscoutSends && waitsFor.length > 0) return { id, status: "not-yet", waitsFor };
    const senders = [glucoseBy, insulin.by, carbs.by].filter((p) => p !== null);
    return {
      id,
      needs: afterNightscout ? product(afterNightscout.id).needs : [],
      limits: noGlucoseAlerts,
      steps: [
        nightscoutStep("check-every-app", ...senders, ...devices, ...followers),
        ...(noGlucoseAlerts.length > 0 ? [] : [nightscoutStep("check-alerts")]),
        nightscoutStep("compare-days"),
        {
          ...nightscoutStep("turn-off-nightscout-connector"),
          ...(turnsOn.length > 0 ? { turnsOn } : {}),
          ...(afterNightscout ? { before: afterNightscout.id } : {}),
        },
        ...(afterNightscout?.steps ?? []),
        nightscoutStep("export-nightscout"),
        nightscoutStep("stop-nightscout"),
      ],
    };
  }

  const server = serverChapter();
  const alertsNeedServer = alerts.some((id) => ownerFirst.includes(id));

  const drafts = [
    ...beforeFirstReading(),
    firstReadingChapter(),
    ...(alertsNeedServer ? [server] : []),
    alertsChapter,
    moreAlertsChapter,
    // An ending service is worth its history only, and that cannot wait for the rest of the plan.
    retired.length > 0 ? chapterOf("import", retired) : null,
    ...(fromNightscout ? [followersDraft, ...senderChapters()] : [insulinDraft]),
    ...(alertsNeedServer ? [] : [server]),
    moreData,
    fromNightscout ? turnOffChapter() : followersDraft,
  ].filter((draft): draft is Draft => draft !== null);

  const connectsLater = drafts.some(
    ({ id, steps = [] }) => id === "turn-off-nightscout" && steps.length > 0
  );

  const safeToStopAfter =
    lostGlucose || (firstSource === null && !onlyMeter) ? null : "first-reading";
  const stopIndex = drafts.findIndex(({ id }) => id === safeToStopAfter);

  const covered: Plan["covered"][number][] = [];
  if (glucoseBy !== null && !lateGlucose) {
    if (sensor && ofSensor !== glucoseBy) covered.push({ what: "sensor", by: glucoseBy });
    if (pump && ofSystem === glucoseBy) covered.push({ what: "pump", by: glucoseBy });
  }
  const paths = { glucose: glucose.by, insulin: insulin.by, carbs: carbs.by };
  for (const what of withRole("app", "account")) {
    const by = coveredBy(what, paths, glucoseBy);
    if (by !== null) covered.push({ what, by });
  }
  if (glucoseFrom) for (const what of moreApps) covered.push({ what, by: glucoseFrom });

  return {
    chapters: drafts.map((draft, index) => ({
      status: "to-do",
      steps: [],
      needs: [],
      limits: [],
      notYet: [],
      alternatives: [],
      pumpAccounts: [],
      asks: [],
      waiting: [],
      waitsFor: [],
      ...draft,
      optional: stopIndex >= 0 && index > stopIndex,
    })),
    safeToStopAfter,
    covered,
    dosesBy: brings.get("insulin"),
    glucoseBy: brings.get("glucose"),
    dosesAfterNightscout,
    leftOut: leftOut.map((each) => ({ ...each, later: each.later && connectsLater })),
    sources: {
      glucose: glucoseBy ?? undefined,
      insulin: insulinDraft?.coveredBy ?? insulinDraft?.steps?.find((s) => s.product)?.product,
    },
    reminders: ["keep-device-alarms"],
  };
}
