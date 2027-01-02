import { INSTALL_PLACE_IDS } from "../install/guide-ids.js";
import { matrix as pinnedMatrix, type Matrix, type PumpId, type SensorApp } from "./matrix.js";
import {
  NIGHTSCOUT_OFF,
  connectsNightscout,
  planFor,
  systemOptions,
  type Plan,
  type Selections,
  type SystemId,
} from "./plan.js";
import {
  CHAT_APPS,
  MORE_SOURCES,
  PRODUCTS,
  SENSOR_APPS,
  isUnlistedSystem,
  product,
  type ProductId,
  type StepKind,
} from "./products.js";
import {
  APP_NOT_SURE,
  DISPLAYS,
  MAKER_APP,
  NO_APP,
  NO_PHONE,
  PEOPLE,
  PLACE_IDS,
  fitsPhone,
  phoneFor,
  phoneQuestion,
  question,
  type AppChoice,
  type Asker,
  type PhoneAnswer,
  type PlaceId,
  systemApp,
} from "./questions.svelte.js";
import { afterNightscout } from "./still-on.js";
import { QUESTION_IDS, type Answers, type Option, type QuestionId } from "./types.js";

/** What the answers mean now: the questions that apply, and what the plan is made from. */
export interface Reading {
  readonly asker: Asker;
  readonly questions: readonly QuestionId[];
  /** The app that reads the sensor, when it is not the app of its maker. */
  readonly readers: readonly ProductId[];
  readonly selections: Selections;
}

const chose = (answers: Answers, id: QuestionId, option: string) =>
  answers[id]?.includes(option) === true;

/** The offered ones of the ids that a person selected. A saved id can be of an older guide. */
const offered = <T extends string>(ids: readonly T[], chosen: readonly string[] = []) =>
  ids.filter((id) => chosen.includes(id));

/** The chat apps for alerts, in the order of the person: the first one is in "Set up alerts". */
const chatsOf = ({ chat = [] }: Answers) =>
  [...new Set(chat)].flatMap((id) => CHAT_APPS.find((app) => app === id) ?? []);

/**
 * The apps that can read the sensor and send to Nocturne, for each phone. When the matrix has no
 * apps for the sensor, nobody knows which of them can, so the person sees each one. An app that the
 * person selected stays when a newer matrix does not list it: a gap there is not a no.
 */
function appsFor(known: readonly SensorApp[], selected: readonly string[] = []): AppChoice[] {
  const listed = known.flatMap(({ id, ...facts }) => {
    const app = SENSOR_APPS.find((other) => other === id);
    return app ? [{ id: app, ...facts }] : [];
  });
  const others = SENSOR_APPS.filter((id) => !listed.some((app) => app.id === id));
  return known.length > 0
    ? [...listed, ...offered(others, selected).map((id) => ({ id, unlisted: true }))]
    : SENSOR_APPS.map((id) => ({ id }));
}

/**
 * The answers after one of them changes. Another sensor asks again which app reads it, unless the
 * answer fits both sensors. An app for another phone stays as it is: see `misfits`. An empty answer
 * is a question that waits, and a missing one is from a guide that did not ask.
 */
export function withAnswer(
  answers: Answers,
  id: QuestionId,
  options: string[],
  matrix: Matrix = pinnedMatrix
): Answers {
  const next = { ...answers, [id]: options };
  const [before, after] = [answers[id]?.[0], options[0]];
  if (before === after) return next;
  const [runner] = answers.runner ?? [];
  if (id === "pump" && runner && isUnlistedSystem(runner)) {
    const pump = matrix.pumps.find((known) => known.id === after);
    const runs = pump && systemOptions(pump.id, matrix).some((option) => option.id === runner);
    return runs ? next : { ...next, runner: [] };
  }
  if (!answers.app) return next;
  // With a phone and without one, other answers fit.
  if (id === "phone" && [before, after].includes(NO_PHONE)) {
    return SENSOR_APPS.some((app) => chose(answers, "app", app)) ? next : { ...next, app: [] };
  }
  if (id !== "glucose") return next;
  const [app] = answers.app;
  const listed = matrix.sensors
    .filter((sensor) => sensor.id === after)
    .flatMap((sensor) => matrix.sensorApps(sensor.id));
  const fits = [MAKER_APP, NO_APP, APP_NOT_SURE].includes(app)
    ? matrix.sensors.some((sensor) => sensor.id === before)
    : listed.some((other) => other.id === app);
  return fits ? next : { ...next, app: [] };
}

/** What runs the pump, and whether it is an app for another phone. */
function runnerOf(
  answers: Answers,
  pump: PumpId,
  phone: PhoneAnswer | undefined,
  matrix: Matrix
): { system?: SystemId; fits: boolean } {
  const option = systemOptions(pump, matrix, answers.runner).find(({ id }) =>
    chose(answers, "runner", id)
  );
  const app = option && systemApp(pump, option);
  const fits = !app || fitsPhone(app, phone);
  return { system: fits ? option?.id : undefined, fits };
}

export function readAnswers(answers: Answers, name = "", matrix: Matrix = pinnedMatrix): Reading {
  const self = !chose(answers, "who", "caregiver") && !chose(answers, "who", "helper");
  const both = chose(answers, "start", "both");
  const hasSite = both || chose(answers, "start", "nocturne");
  const onlyMeter = chose(answers, "glucose", "meter");
  const usesPump = chose(answers, "insulin", "pump");
  const answeredInsulin = usesPump || offered(["pen", "none"], answers.insulin).length > 0;
  const pumpIds = matrix.pumps.map(({ id }) => id);
  const pump = usesPump ? offered(pumpIds, answers.pump)[0] : undefined;
  const places: PlaceId[] = offered(PLACE_IDS, answers.places);
  const hasPhone = onlyMeter || !chose(answers, "phone", NO_PHONE);
  const [phone] = onlyMeter ? [] : offered(["iphone", "android"], answers.phone);
  const phoneAnswer = hasPhone ? phone : NO_PHONE;
  const asksViewer = !self && places.includes("phone");
  // A person without a phone for the readings can still have one to look at them.
  const viewerPhone = self
    ? phone
    : asksViewer
      ? offered(["iphone", "android"], answers.viewer)[0]
      : undefined;
  const [answeredHosting] = offered(["hosted", "self-hosted"], answers.hosting);
  const hosting = hasSite ? undefined : answeredHosting;

  const views = places.flatMap((place) => offered(DISPLAYS[place], answers.displays));
  const followers: ProductId[] = [
    ...views.filter((id) => fitsPhone(id, viewerPhone)),
    ...offered(["family", "school", "clinic"], answers.people).map((id) => PEOPLE[id]),
  ];
  const sensor = onlyMeter
    ? undefined
    : offered(
        matrix.sensors.map(({ id }) => id),
        answers.glucose
      )[0];
  const known = sensor ? matrix.sensorApps(sensor) : [];
  const sensorApps = appsFor(known, answers.app);
  const readers = onlyMeter
    ? []
    : offered(
        sensorApps.map(({ id }) => id).filter((id) => fitsPhone(id, phoneAnswer)),
        answers.app
      );
  const runner = pump
    ? runnerOf(answers, pump, phoneAnswer, matrix)
    : { system: undefined, fits: true };
  const appFits = !sensorApps.some(
    ({ id }) => chose(answers, "app", id) && !fitsPhone(id, phoneAnswer)
  );
  const withoutChat = {
    start: both || chose(answers, "start", "nightscout") ? "nightscout" : "new",
    hasSite,
    hosting,
    server: hosting === "self-hosted" ? offered(INSTALL_PLACE_IDS, answers.server)[0] : undefined,
    sensor: onlyMeter ? "none" : sensor,
    noApp:
      !onlyMeter &&
      !phone &&
      (chose(answers, "app", NO_APP) || (!hasPhone && chose(answers, "app", APP_NOT_SURE))),
    pump: answeredInsulin && !usesPump ? "none" : pump,
    usesPump,
    handOver: chose(answers, "who", "helper"),
    caregiver: chose(answers, "who", "caregiver"),
    system: runner.system,
    unfit: [...(appFits ? [] : (["app"] as const)), ...(runner.fits ? [] : (["system"] as const))],
    unfitViews: views.filter((id) => !fitsPhone(id, viewerPhone)),
    products: [...new Set([...followers, ...readers])],
    more: offered(MORE_SOURCES, answers.more).filter((id) => fitsPhone(id, phoneAnswer)),
  } satisfies Selections;
  // A place for alerts is of no use without a rule.
  const makesRules = planFor(withoutChat, matrix).chapters.some(({ steps }) =>
    steps.some(({ kind }) => kind === "make-alert-rule")
  );
  const chats = makesRules ? chatsOf(answers) : [];
  const onServer = withoutChat.more.find((id) => product(id).ownerSetsUp);
  // A site that is there needs the answer only for what the owner of a server turns on.
  const asksHosting = !hasSite || chats.length > 0 || onServer !== undefined;

  const applies: Partial<Record<QuestionId, boolean>> = {
    phone: !onlyMeter,
    app: !onlyMeter,
    pump: usesPump,
    runner: pump !== undefined,
    viewer: asksViewer,
    displays: places.length > 0,
    chat: makesRules,
    hosting: asksHosting,
    server: hosting === "self-hosted",
  };
  return {
    asker: {
      self,
      helps: chose(answers, "who", "helper"),
      name,
      sensor,
      sensorMaker: sensor && matrix.makerOf(sensor),
      makerApp: sensor && matrix.makerAppOf(sensor),
      pump,
      places,
      sensorApps,
      phone: phoneAnswer,
      viewerPhone,
      runner: answers.runner,
      knowsApps: known.length > 0,
      chats,
      onServer,
      hasSite,
    },
    questions: QUESTION_IDS.filter((id) => applies[id] ?? true),
    readers,
    selections: {
      ...withoutChat,
      hosting: asksHosting ? answeredHosting : hosting,
      products: [...withoutChat.products, ...chats],
    },
  };
}

/** The selected options of a question, in its own order. An answer that does not apply has none. */
export function selectedOptions(
  { questions, asker }: Reading,
  answers: Answers,
  id: QuestionId
): Option[] {
  if (!questions.includes(id)) return [];
  return question(id, asker).options.filter((option) => chose(answers, id, option.id));
}

/** A selected app that is for another phone than the one of a later answer. */
export interface Misfit {
  readonly question: QuestionId;
  readonly option: Option;
  /** The question about the phone, and its answer. */
  readonly about: "phone" | "viewer";
  readonly phone: PhoneAnswer;
}

/**
 * The selected apps that do not fit the phone. The answer stays and is not used: the part of the
 * plan that needs it waits, and the answer counts again when the phone changes back.
 */
export const misfits = ({ questions, asker }: Reading, answers: Answers): Misfit[] =>
  questions.flatMap((id) => {
    const phone = phoneFor(id, asker);
    if (!phone) return [];
    return (question(id, asker).otherPhone ?? [])
      .filter((option) => chose(answers, id, option.id))
      .map((option) => ({ question: id, option, about: phoneQuestion(id, asker), phone }));
  });

/** The last steps of the first-run setup of a site. */
const SETUP_ENDS: readonly StepKind[] = [
  "connect-in-setup",
  "connect-nightscout-in-setup",
  "skip-source-in-setup",
];

/** The end of the first-run setup of a site with this hosting, for each source that it can connect. */
export function setupEnds(hosting: NonNullable<Selections["hosting"]>): string[] {
  const sources = ["nocturne", "meter", ...PRODUCTS.map(({ id }) => id)];
  return sources.flatMap((source) =>
    SETUP_ENDS.map((kind) => `${[source, hosting].sort().join("+")}/${kind}`)
  );
}

/**
 * The plan for the answers and the finished steps. The first-run setup of a site runs one time:
 * when it is behind the person and they then change the first source, the new one is connected like
 * on each other site that exists.
 */
export function planOf({ selections }: Reading, done: readonly string[]): Plan {
  const before = planWithSite(selections, done);
  // With a step that connects Nightscout again, the others must leave its data off before that step.
  const connectsAgain = before.chapters.some(({ steps }) =>
    steps.some((step) => connectsNightscout(step) && !done.includes(step.id))
  );
  if (selections.start !== "nightscout" || !done.includes(NIGHTSCOUT_OFF)) return before;
  if (connectsAgain) {
    const chapters = before.chapters.map((chapter) => ({
      ...chapter,
      nightscoutComesBack: true as const,
    }));
    return { ...before, chapters };
  }
  const plan = planWithSite({ ...selections, nightscoutIsOff: true }, done);
  const { dosesAfterNightscout: after, leftOut } = plan;
  const now = (by: ProductId | undefined) => (by === "nightscout" ? after : by);
  return {
    ...plan,
    nightscoutIsOff: true,
    chapters: plan.chapters.map((chapter) => ({
      ...chapter,
      steps: chapter.steps
        .filter(({ id, kind }) => !BEFORE_NIGHTSCOUT_IS_OFF.includes(kind) || done.includes(id))
        .map(({ leavesOff, ...step }) => ({
          ...step,
          id: afterNightscout(step.id),
          ...(leavesOff && {
            leavesOff: leavesOff.flatMap((each) => {
              const by = now(each.by);
              return each.untilNightscoutIsOff || !by ? [] : [{ ...each, by }];
            }),
          }),
        })),
    })),
    dosesBy: now(plan.dosesBy),
    glucoseBy: now(plan.glucoseBy),
    leftOut: leftOut.flatMap((each) => {
      const doses = now(each.doses);
      if (!doses || doses === each.what) return [];
      const by = [...new Set(each.by.flatMap((id) => now(id) ?? []))];
      const lacksGlucose = plan.glucoseBy === "nightscout" && !after;
      return [{ ...each, by, doses, ...(lacksGlucose ? { lacksGlucose } : {}) }];
    }),
  };
}

/** What a person looks at before they turn Nightscout off. A later answer makes no new one. */
const BEFORE_NIGHTSCOUT_IS_OFF: readonly StepKind[] = [
  "check-nobody-uses-nightscout",
  "check-alerts",
  "check-every-app",
  "compare-days",
];

function planWithSite(selections: Selections, done: readonly string[]): Plan {
  const plan = planFor(selections);
  const { hosting, hasSite } = selections;
  if (hasSite || !hosting) return plan;
  const ends = setupEnds(hosting);
  const ended = done.filter((id) => ends.includes(id));
  if (ended.length === 0) return plan;
  const steps = plan.chapters.flatMap((chapter) => chapter.steps);
  return steps.some(({ id }) => ended.includes(id))
    ? plan
    : planFor({ ...selections, hasSite: true });
}
