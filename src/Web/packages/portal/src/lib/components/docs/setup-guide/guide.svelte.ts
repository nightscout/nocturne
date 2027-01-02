import { z } from "zod";
import { INSTALL_PLACE_IDS, SHARED_GUIDE_IDS, placeOf } from "../install/guide-ids.js";
import { isDuckDns } from "../install/guide.svelte.js";
import { docsSite } from "#lib/components/docs/site/site.svelte.js";
import { hosting } from "#lib/components/docs/hosting/hosting.svelte.js";
import { RELEASE_KNOWS_GUIDE } from "#lib/data/nocturne-release.js";
import {
  misfits,
  planOf,
  readAnswers,
  selectedOptions,
  withAnswer,
  type Misfit,
  type Reading,
} from "./answers.js";
import { withEarlierSteps } from "./earlier-steps.js";
import { forgetInstallations } from "./installations.svelte.js";
import type { PlanCopy } from "./plan-copy.js";
import { planProducts } from "./plan-link.js";
import { TIMES_KEY, type ChapterId } from "./ids.js";
import { GuidePace } from "./pace.js";
import { pictureOf } from "./picture.svelte.js";
import {
  NIGHTSCOUT_OFF,
  NIGHTSCOUT_STOPPED,
  connectsNightscout,
  productOfSystem,
  type Chapter,
  type Plan,
  type PlanStep,
} from "./plan.js";
import { PHONE_ACCOUNTS, PRODUCTS, SENSOR_ACCOUNT, product, type ProductId } from "./products.js";
import {
  connections,
  isDone,
  isExtra,
  isFinished,
  isLeft,
  lacksGlucose,
  waiting,
  type Connection,
} from "./progress.js";
import { APP_NOT_SURE, MAKER_APP, NO_APP, NO_PHONE, question } from "./questions.svelte.js";
import {
  afterNightscoutOff,
  hasDosesOff,
  isStepOf,
  stillOn,
  withAllSwitches,
  withOnlyGlucose,
  withoutAccount,
  type StillOn,
} from "./still-on.js";
import type { StepReader } from "./steps.svelte.js";
import { noAppText, noWayText } from "./text.svelte.js";
import {
  QUESTION_IDS,
  type Answers,
  type Option,
  type Question,
  type QuestionId,
  type TopicId,
} from "./types.js";

// @wc-ignore
const STORAGE_KEY = "nocturne-docs:setup-guide";
const KEEP_MS = 90 * 24 * 60 * 60 * 1000;
export const NAME_LENGTH = 40;

const Saved = z.object({
  answers: z.record(z.string(), z.array(z.string())),
  open: z.array(z.string()),
  name: z.string().max(NAME_LENGTH),
  done: z.array(z.string()),
  aside: z.array(z.string()).default([]),
  mapped: z.boolean(),
  savedAt: z.number(),
});
type SavedGuide = z.infer<typeof Saved>;

function readSaved(raw: string | null): SavedGuide | undefined {
  try {
    const saved = raw === null ? undefined : Saved.safeParse(JSON.parse(raw)).data;
    return saved && Date.now() - saved.savedAt < KEEP_MS ? saved : undefined;
  } catch {
    return undefined;
  }
}

const EMPTY = { answers: {}, open: [], name: "", done: [], aside: [], mapped: false };

const TOPICS: readonly TopicId[] = [
  "who",
  "start",
  "glucose",
  "insulin",
  "places",
  "people",
  "more",
  "hosting",
];

/** The parts that a chat app adds steps to. */
const CHAT_PARTS: readonly string[] = ["server", "alerts", "more-alerts"] satisfies ChapterId[];

export interface StepPlace {
  readonly chapter: Chapter;
  readonly step: PlanStep;
  readonly index: number;
}

/** The answers and the finished steps of one person. They stay in the storage of the browser. */
export class SetupGuide {
  answers = $state<Answers>({});
  /** The questions a person left open with "Skip" or "I'm not sure". */
  open = $state<QuestionId[]>([]);
  name = $state("");
  /** Finished steps, by the id that the plan gives them. */
  done = $state.raw<string[]>([]);
  /** Parts that the person left for later. The guide does not offer them as the next part. */
  aside = $state<string[]>([]);
  /** The person saw the plan, so a changed answer is held until they save it. */
  mapped = $state(false);
  /** The page runs in a browser and has read what it saved. */
  started = $state(false);
  /**
   * What the part that finished a moment ago connected. Its lines draw themselves one time, and not
   * after Back.
   */
  lit: readonly Connection[] = [];
  /** The plan is new, so the map puts it together one time. */
  assembling = false;
  /** Where the logo of a new answer starts its way into the picture on a phone. */
  travelsFrom: DOMRect | undefined;

  private readonly pace = new GuidePace();

  /** The question with the link that opened the question about a phone. */
  returnTo: QuestionId | undefined;

  /** The last answer added a place, and the person did not say yet what they use there. */
  private hasNewPlace = false;

  readonly reading = $derived(this.read(this.answers));
  /** The selected apps that are for another phone. The guide asks their questions again. */
  readonly misfits = $derived(misfits(this.reading, this.answers));
  /** The ones that a part of the plan needs. The plan is complete without what else a person uses. */
  readonly blockers = $derived(this.misfits.filter(({ question }) => question !== "more"));
  /** The data of the person goes to Nightscout now, so its parts move it. */
  readonly moves = $derived(this.reading.selections.start === "nightscout");
  /** The questions before the plan. */
  private readonly opening = $derived<readonly QuestionId[]>(
    this.reading.questions.filter((id) => id !== "chat")
  );
  readonly topics = $derived(
    TOPICS.filter((topic) => this.opening.some((id) => this.question(id).topic === topic))
  );
  readonly plan = $derived(planOf(this.reading, this.done));
  /** Nightscout can still send what nothing else sends. */
  readonly hasNightscout = $derived(this.moves && !this.plan.nightscoutIsOff);
  /**
   * A test alert arrived, so the alerts work without a chat app too. A caregiver can need the app
   * for the test alert itself, and then the step before it is sufficient.
   */
  private readonly canAskChat = $derived.by(() => {
    const last = this.reading.selections.caregiver ? "keep-device-alarms" : "make-alert-rule";
    return this.plan.chapters.some(({ steps }) =>
      steps.some((step) => step.kind === last && this.isDone(step))
    );
  });
  /** The questions that a person can answer now. */
  readonly questions = $derived(
    this.reading.questions.filter(
      (id) => id !== "chat" || (this.mapped && (this.canAskChat || this.answered(id)))
    )
  );
  /** "Set up alerts" asks this one time. */
  readonly asksChat = $derived(this.questions.includes("chat") && !this.answered("chat"));
  /** The person selected a chat app a moment ago, and the guide does not know yet who runs the site. */
  readonly asksHosting = $derived(
    this.reading.asker.hasSite && this.reading.asker.chats.length > 0 && this.waits("hosting")
  );
  /** The site is there, and the person went through its first-run setup. */
  readonly siteReady = $derived(
    this.plan.chapters.every((chapter) => chapter.id !== "site" || this.finished(chapter))
  );
  /** What the setup of Nocturne can use of the plan. */
  readonly products = $derived(planProducts(this.plan, this.siteReady));
  readonly picture = $derived(pictureOf(this.reading, this.answers, this.plan));
  readonly connections = $derived(connections(this.plan, this.done));
  /** The part to do next. A part for later is never the next one. */
  readonly next = $derived(this.nextAfter());
  /** Glucose shows in Nocturne, and the person saw it. */
  readonly glucoseShows = $derived.by(() => {
    const { connected } = this.connections;
    const { nightscoutIsOff, glucoseBy } = this.plan;
    // The first reading was from Nightscout, and a new sensor can have another source.
    const waits = nightscoutIsOff && glucoseBy !== undefined && !connected.has(glucoseBy);
    return connected.has("nocturne") && !waits;
  });
  /** What is on in Nocturne and does not fit this plan. */
  readonly stillOn = $derived(
    stillOn(this.plan, this.done, (source) => this.connections.connected.has(source))
  );
  /** The cards of the plan. One that waits for the new source of the doses is not for today. */
  readonly cards = $derived.by(() => {
    const cards = this.stillOn.filter(({ form }) => form !== "later");
    const connects = (chapter: Chapter | undefined, { doses }: StillOn) =>
      chapter?.steps.some((step) => step.product === doses) === true;
    const isSoon = (card: StillOn) =>
      card.doses !== undefined &&
      !card.dosesAreOn &&
      this.next !== undefined &&
      !connects(this.next, card) &&
      this.plan.chapters.some((chapter) => connects(chapter, card));
    return { now: cards.filter((card) => !isSoon(card)), soon: cards.filter(isSoon) };
  });
  /** Nothing is left that a person can do, except to turn Nightscout off. */
  readonly complete = $derived(
    this.blockers.length === 0 &&
      this.stillOn.length === 0 &&
      this.plan.chapters.every(
        (chapter) => isExtra(chapter, this.done) || !isLeft(chapter, this.done)
      )
  );
  /** The parts that nobody can do yet. With one of them, the setup is at its end and not whole. */
  readonly waiting = $derived(waiting(this.plan));
  /** What has alarms. With an open question, the guide does not know all of it and names none. */
  private readonly alarms = $derived.by<StepReader["alarms"]>(() => {
    const { sensor, pump, system } = this.reading.selections;
    if (!sensor || (pump !== "none" && !system)) return undefined;
    const from = pump && pump !== "none" && system ? productOfSystem(pump, system) : null;
    const apps = [from, ...this.reading.readers.filter((id) => id !== from)];
    return [
      ...(sensor === "none" ? [] : (["sensor"] as const)),
      ...(pump === "none" ? [] : (["pump"] as const)),
      ...apps.flatMap((id) =>
        id !== null && product(id).role === "app" ? [{ app: product(id).name }] : []
      ),
    ];
  });
  /** The person has no phone, and does not know if an app reads the sensor. */
  private readonly skippedApp = $derived(
    this.reading.asker.phone === NO_PHONE && this.answers.app?.includes(APP_NOT_SURE) === true
  );
  /** What to say about a sensor that no known way reads, so that the plan never gets to a reading. */
  readonly unreadable = $derived.by(() => {
    const { chapters } = this.plan;
    const [sensor] = this.selected("glucose");
    const { sensor: id, noApp } = this.reading.selections;
    if (!sensor || this.skippedApp || !lacksGlucose(this.plan)) return undefined;
    // Nightscout brings the readings of a sensor that Nocturne cannot read.
    if (this.hasNightscout && !noApp) return undefined;
    const hasSite = !chapters.some((c) => c.id === "site" && !this.finished(c));
    if (!noApp || !id || id === "none") return noWayText(sensor.title, hasSite);
    const account = SENSOR_ACCOUNT[id];
    const from = account && {
      name: product(account).name,
      onPhone: PHONE_ACCOUNTS.includes(account),
    };
    return noAppText(sensor.title, from, { hasSite, fromNightscout: this.hasNightscout });
  });
  /**
   * The person has no phone, and did not say yet if an app reads the sensor, which changes the
   * plan.
   */
  readonly asksForApp = $derived.by(() => {
    const { asker, questions } = this.reading;
    if (!this.mapped || asker.phone !== NO_PHONE || this.misfitsOf("app").length > 0) return false;
    if (!questions.includes("app") || this.answered("app")) return false;
    if (this.skippedApp && lacksGlucose(this.plan)) return true;
    const [withApp, without] = [MAKER_APP, NO_APP].map((app) =>
      planOf(this.read({ ...this.answers, app: [app] }), this.done)
    );
    const stepsOf = ({ chapters }: Plan) =>
      chapters.map(({ id, status, waitsFor, steps }) =>
        [id, status, ...waitsFor, ...steps.map((step) => step.id)].join()
      );
    return stepsOf(without).join(" ") !== stepsOf(withApp).join(" ");
  });
  /**
   * The browser prints the screen now. A page of paper can get to other people, so a step then has
   * no address in it.
   */
  printing = $state(false);
  /** The store lets only a domain through, so this has no path and no end of its own. */
  // @wc-ignore
  readonly site = $derived(docsSite.address === null ? undefined : `https://${docsSite.address}`);
  readonly stepReader = $derived<StepReader>({
    asker: this.reading.asker,
    who: this.pick("who", ["self", "caregiver", "helper"]),
    phone: this.pick("phone", ["iphone", "android", "none"]),
    noApp: this.reading.selections.noApp,
    server: this.pick("server", INSTALL_PLACE_IDS),
    hosting: this.reading.selections.hosting,
    pump: this.selected("pump")[0]?.title,
    alarms: this.alarms,
    moves: this.hasNightscout,
    lacksReadings: this.connections.connected.has("nocturne") && !this.glucoseShows,
    forSetup: this.products.length > 0,
    switchedOff: PRODUCTS.map(({ id }) => id).filter((id) => hasDosesOff(id, this.done)),
    keepsGlucose: Object.fromEntries(
      this.stillOn.flatMap(({ what, glucose, step }) => (step && glucose ? [[what, glucose]] : []))
    ),
    carries: this.products.length > 0 && RELEASE_KNOWS_GUIDE,
    site: this.printing ? undefined : this.site,
  });
  readonly begun = $derived(Object.keys(this.answers).length > 0 || this.open.length > 0);

  /** The answers, with the domain that the person entered. */
  private read(answers: Answers): Reading {
    const reading = readAnswers(answers, this.name);
    const { host } = docsSite;
    const ownDomain = host === null ? undefined : !isDuckDns(host);
    return { ...reading, selections: { ...reading.selections, ownDomain } };
  }

  question(id: QuestionId): Question {
    return question(id, this.reading.asker);
  }

  /** The selected options of a question that applies. */
  selected(id: QuestionId): Option[] {
    return selectedOptions(this.reading, this.answers, id);
  }

  private pick<T extends string>(id: QuestionId, options: readonly T[]): T | undefined {
    return options.find((option) => this.selected(id).some((chosen) => chosen.id === option));
  }

  answered(id: QuestionId): boolean {
    return this.selected(id).length > 0;
  }

  /** The selected apps of this question that do not fit the phone. */
  misfitsOf(id: QuestionId): Misfit[] {
    return this.misfits.filter(({ question }) => question === id);
  }

  /** The selected apps that do not fit any more with this answer, for any question about the phone. */
  misfitsWith(id: QuestionId, options: string[]): Misfit[] {
    const answers = withAnswer(this.answers, id, options);
    return misfits(this.read(answers), answers).filter(
      ({ question, option, about }) =>
        question !== id &&
        (about === id || !this.misfitsOf(question).some((known) => known.option.id === option.id))
    );
  }

  answer(id: QuestionId, options: string[]): void {
    if (id === "places") {
      const before = this.answers.places ?? [];
      this.hasNewPlace = options.some((place) => !before.includes(place));
    }
    if (id === "displays") this.hasNewPlace = false;
    if (id === "chat" && options.some((app) => !this.answers.chat?.includes(app))) {
      this.aside = this.aside.filter((part) => !CHAT_PARTS.includes(part));
    }
    this.answers = withAnswer(this.answers, id, options);
    this.open = this.open.filter((other) => other !== id);
    this.openApp();
    // The other docs pages then show the same path.
    if (id === "hosting" && options.length > 0) {
      hosting.choose(options[0] === "self-hosted" ? "self-host" : "managed");
    }
    this.save();
  }

  leaveOpen(id: QuestionId): void {
    if (id === "app") {
      const noPhone = this.reading.asker.phone === NO_PHONE;
      this.answer(id, [noPhone ? APP_NOT_SURE : MAKER_APP]);
      return;
    }
    delete this.answers[id];
    if (id === "displays") this.hasNewPlace = false;
    if (!this.open.includes(id)) this.open.push(id);
    this.save();
  }

  call(name: string): void {
    this.name = name.slice(0, NAME_LENGTH);
    this.save();
  }

  /** Not answered, and not left open: the guide still has to ask it. */
  private waits(id: QuestionId): boolean {
    return this.misfitsOf(id).length > 0 || (!this.answered(id) && !this.open.includes(id));
  }

  /** The question after this one, or null for the plan. A person who changes one answer goes back. */
  after(id: QuestionId): QuestionId | null {
    if (this.mapped && this.hasNewPlace && (id === "places" || id === "viewer")) {
      const asksViewer = id === "places" && this.opening.includes("viewer") && this.waits("viewer");
      return asksViewer ? "viewer" : "displays";
    }
    const rest = this.opening.slice(this.opening.indexOf(id) + 1);
    // The answers on the way back do not need to be given again.
    if (!this.mapped && this.returnTo && (id === "phone" || id === "viewer")) {
      const back = rest.find((other) => this.waits(other) || other === this.returnTo);
      if (back) return back;
    }
    return (this.mapped ? rest.find((other) => this.waits(other)) : rest[0]) ?? null;
  }

  before(id: QuestionId): QuestionId | null {
    return this.opening[this.opening.indexOf(id) - 1] ?? null;
  }

  /** Where a person who left during the questions continues. */
  firstUnanswered(): QuestionId | null {
    return this.opening.find((id) => this.waits(id)) ?? null;
  }

  finished(chapter: Chapter): boolean {
    return isFinished(chapter, this.done);
  }

  /** The finished parts that a new answer takes out of the plan, or opens again and changes. */
  undoneBy(id: QuestionId, options: string[]): Chapter[] {
    const next = planOf(this.read(withAnswer(this.answers, id, options)), this.done);
    // A part that only gets more steps keeps what the person did in it.
    const kept = (chapter: Chapter) =>
      next.chapters.some(
        (after) =>
          after.id === chapter.id &&
          (this.finished(after) ||
            (after.status === "to-do" &&
              chapter.steps.every(({ id }) => after.steps.some((step) => step.id === id))))
      );
    return this.plan.chapters.filter((chapter) => this.finished(chapter) && !kept(chapter));
  }

  /** The first part with something left in it, or the first one after `chapter`. */
  nextAfter(chapter?: Chapter): Chapter | undefined {
    const { chapters } = this.plan;
    return chapters
      .slice(chapter ? chapters.findIndex(({ id }) => id === chapter.id) + 1 : 0)
      .find(
        (other) =>
          !isExtra(other, this.done) && !this.aside.includes(other.id) && isLeft(other, this.done)
      );
  }

  isDone(step: PlanStep): boolean {
    return isDone(step, this.done);
  }

  /** What is left to do for the chat apps. */
  chatStep(): PlanStep | undefined {
    return this.plan.chapters
      .filter(({ id }) => CHAT_PARTS.includes(id))
      .flatMap(({ steps }) => steps)
      .find((step) => !this.isDone(step));
  }

  /** The step to open in a part: the first one that is left, or the first one to look at again. */
  nextStep(chapter: Chapter): PlanStep | undefined {
    return chapter.steps.find((step) => !this.isDone(step)) ?? chapter.steps[0];
  }

  find(stepId: string): StepPlace | undefined {
    for (const chapter of this.plan.chapters) {
      const index = chapter.steps.findIndex(({ id }) => id === stepId);
      if (index !== -1) return { chapter, step: chapter.steps[index], index };
    }
    return undefined;
  }

  finish(step: PlanStep): void {
    const chapter = this.find(step.id)?.chapter;
    const before = chapter && this.finished(chapter);
    // Nightscout is on again, so the steps that turn it off and stop its site are to do again.
    if (connectsNightscout(step) && !this.isDone(step)) {
      this.done = this.done.filter((id) => id !== NIGHTSCOUT_OFF && id !== NIGHTSCOUT_STOPPED);
    }
    // A domain that comes later can add a step to an installation that is finished.
    const added = withEarlierSteps(step.id).filter((id) => !this.done.includes(id));
    this.done = [...this.done, ...added];
    // The page of the account has one state, so the same step with other switches is not done now.
    if (step.kind === "enter-account" && step.product) {
      const { product: account } = step;
      this.done = this.done.filter(
        (id) => id === step.id || !isStepOf(account, id) || id.split("/")[1] !== step.kind
      );
    }
    if (step.id === NIGHTSCOUT_OFF) this.done = afterNightscoutOff(step, this.done);
    this.save();
    if (!chapter || before || !this.finished(chapter)) return;
    const { selections } = this.reading;
    this.pace.finished(chapter, selections);
    if (chapter.id === "first-reading") this.pace.sawGlucose(selections);
  }

  /** The account is off, so each of its steps is to do again when the plan needs it. */
  turnedOff(what: ProductId): void {
    this.done = withoutAccount(what, this.done);
    this.save();
  }

  leftGlucoseOn(what: ProductId): void {
    this.done = withOnlyGlucose(what, this.done);
    this.save();
  }

  turnedSwitchesOn(what: ProductId): void {
    this.done = withAllSwitches(what, this.done);
    this.save();
  }

  /** The person opened a step, or its help. */
  opened({ chapter, step }: StepPlace, stuck: boolean): void {
    const { selections } = this.reading;
    this.pace.began(chapter, selections);
    if (stuck) this.pace.stuck(step, chapter, selections);
  }

  /** One more second on a step of `chapter`. */
  used(chapter: Chapter): void {
    this.pace.tick(chapter);
  }

  keepTimes(): void {
    this.pace.save();
  }

  forgetTimes(): void {
    this.pace.clear();
  }

  /** Counts a plan from here on, and not what the person did before. */
  countOn(): void {
    this.pace.resume(this.plan, this.done, this.mapped);
  }

  /** What `chapter` connected, for the screen that says that it is finished. */
  light(chapter: Chapter): void {
    const own = chapter.steps.map(({ id }) => id);
    const before = connections(
      this.plan,
      this.done.filter((id) => !own.includes(id))
    ).connected;
    this.lit = [...this.connections.connected].filter((connection) => !before.has(connection));
  }

  setAside({ id }: Chapter): void {
    if (!this.aside.includes(id)) this.aside.push(id);
    this.save();
  }

  takeUp({ id }: Chapter): void {
    if (!this.aside.includes(id)) return;
    this.aside = this.aside.filter((other) => other !== id);
    this.save();
  }

  reachMap(): void {
    if (this.mapped) return;
    this.mapped = true;
    this.assembling = true;
    this.save();
    this.pace.planned(this.reading.selections);
  }

  /** Browser only. Each time that the guide opens. */
  start(): void {
    if (!this.started) this.restore();
    // The switch on another page can have deleted the times, also without a new load of the guide.
    this.pace.start();
    if (this.begun && this.pace.isEmpty) this.countOn();
  }

  private restore(): void {
    docsSite.start();
    try {
      const raw = localStorage.getItem(STORAGE_KEY);
      const saved = readSaved(raw);
      if (saved) {
        this.load(saved);
        // A visit is a use, so the days start again.
        this.save();
      } else if (raw !== null) {
        localStorage.removeItem(STORAGE_KEY);
        this.pace.clear();
      }
    } catch {
      // Storage is blocked. The guide then starts empty.
    }
    this.started = true;
  }

  /**
   * Another tab saved or cleared the guide. Without this, the next click here brings the old one
   * back.
   */
  sync({ key, newValue }: Pick<StorageEvent, "key" | "newValue">): void {
    if (key === null || key === TIMES_KEY) this.pace.start();
    if (key !== null && key !== STORAGE_KEY) return;
    this.load(readSaved(newValue) ?? EMPTY);
  }

  /**
   * Takes the plan of a link. A plan that was here can be of another person, so its name and its
   * site go with it.
   */
  adopt({ answers, open, done, aside, mapped }: PlanCopy): void {
    if (this.begun) this.clear();
    this.load({ answers, open: [...open], name: "", done: [...done], aside: [...aside], mapped });
    this.save();
    this.countOn();
  }

  /** An older guide can have saved a question that is not here now. */
  private load(saved: Omit<SavedGuide, "savedAt">): void {
    this.answers = Object.fromEntries(
      QUESTION_IDS.flatMap((id) => (saved.answers[id] ? [[id, [...saved.answers[id]]]] : []))
    );
    this.open = QUESTION_IDS.filter((id) => saved.open.includes(id));
    this.keepInstallation(saved.done);
    this.keepMakerApp(saved.mapped);
    this.openNewQuestions(saved.mapped);
    this.openApp();
    this.name = saved.name;
    this.done = saved.done
      .flatMap(withEarlierSteps)
      .filter((id, index, all) => all.indexOf(id) === index);
    this.aside = [...saved.aside];
    this.mapped = saved.mapped;
  }

  /** "Not sure" is an open question. An empty answer waits, so the guide asks it. */
  private openApp(): void {
    const { app } = this.answers;
    if (app?.length === 0) this.open = this.open.filter((id) => id !== "app");
    if (this.skippedApp && !this.open.includes("app")) this.open.push("app");
  }

  /**
   * An older guide made a plan for the app of the sensor, and did not ask which app it is. Without
   * a phone, that plan can wait for readings that never come, so there the question is open.
   */
  private keepMakerApp(mapped: boolean): void {
    if (!mapped || this.answers.app) return;
    if (!readAnswers(this.answers).questions.includes("app")) return;
    this.answers.app = this.reading.asker.phone === NO_PHONE ? [] : [MAKER_APP];
    this.open = this.open.filter((id) => id !== "app");
  }

  /** An older guide did not ask these, and its plan is complete without them. */
  private openNewQuestions(mapped: boolean): void {
    if (!mapped) return;
    for (const id of ["viewer", "more"] as const) {
      const isNew = !this.open.includes(id) && !(this.answers[id]?.length ?? 0);
      if (isNew && this.reading.questions.includes(id)) this.open.push(id);
    }
  }

  /** An older guide installed on Linux without an answer about the server. Another one starts again. */
  private keepInstallation(done: readonly string[]): void {
    if (this.answers.server) return;
    const guide = SHARED_GUIDE_IDS.find((other) => done.includes(`${other}/install-server`));
    const place = guide && placeOf(guide);
    if (!place) return;
    this.answers.server = [place];
    this.open = this.open.filter((id) => id !== "server");
  }

  private save(): void {
    const { answers, open, name, done, aside, mapped } = this;
    const saved: SavedGuide = { answers, open, name, done, aside, mapped, savedAt: Date.now() };
    try {
      localStorage.setItem(STORAGE_KEY, JSON.stringify(saved));
    } catch {
      // Storage is blocked. The plan holds for this page load.
    }
  }

  /** Forgets the plan, the name, the site address and the keys of an installation. */
  clear(): void {
    this.load(EMPTY);
    docsSite.clear();
    forgetInstallations();
    this.pace.clear();
    try {
      localStorage.removeItem(STORAGE_KEY);
    } catch {
      // See save.
    }
  }
}

export const guide = new SetupGuide();
