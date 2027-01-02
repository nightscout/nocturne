import { afterEach, describe, expect, it } from "vitest";
import type { DataKind } from "@nocturne/app/constants/setup-sources";
import { guide } from "./guide.svelte.js";
import { copyFragment, readCopy } from "./plan-copy.js";
import { NIGHTSCOUT_OFF, connectsNightscout, type PlanStep } from "./plan.js";
import { product, type ProductId } from "./products.js";
import { keepsOn, syncSwitches } from "./steps.svelte.js";
import type { StillOn } from "./still-on.js";
import type { Answers, QuestionId } from "./types.js";

/*
 * A person follows the guide to the end, changes the answers, follows it again, and goes back to the
 * first answers on another device. Three rules hold in each state:
 *
 * - No two sources send the insulin or the carbs, unless a card says first which one must not.
 * - Nothing asks the person to turn off the only source of the glucose.
 * - At the end, what the plan has a source for comes from that source.
 *
 * The person does what each card and each step says. An app on a phone sends only while the plan
 * connects it: who uses another pump does not use the app of the old one any more.
 */

const START: Readonly<Record<string, Answers>> = {
  new: { start: ["new"] },
  nightscout: { start: ["nightscout"] },
  both: { start: ["both"] },
  ownSite: { start: ["nocturne"] },
};
const INSULIN: Readonly<Record<string, Answers>> = {
  pen: { insulin: ["pen"] },
  // With the other hosting, so that each way through the first-run setup is in the test.
  tslim: {
    insulin: ["pump"],
    pump: ["tslim-x2"],
    runner: ["Control-IQ"],
    hosting: ["self-hosted"],
  },
  loop: { insulin: ["pump"], pump: ["omnipod-dash"], runner: ["loop"] },
  m780: { insulin: ["pump"], pump: ["minimed-780g"], runner: ["SmartGuard"] },
};
// The first-run setup connects CareLink for both, with all its switches on.
const ONLY_TOGETHER = ["m780", "guardian4"];
/**
 * All combinations take too long, so a setup has one of these at most. Left out is thus each pair
 * of them, such as "I have both" with Loop.
 */
const RARE = ["both", "ownSite", "onePlus", "loop", "m780", "remote"];
const GLUCOSE: Readonly<Record<string, Answers>> = {
  g7: { glucose: ["dexcom-g7"] },
  onePlus: { glucose: ["dexcom-one-plus"] },
  guardian4: { glucose: ["guardian-4"] },
};
const MORE: Readonly<Record<string, Answers>> = {
  nothing: { more: ["nothing"] },
  gluroo: { more: ["gluroo"] },
  tidepool: { more: ["tidepool"] },
  remote: { more: ["nocturneremote"] },
};
const ALWAYS: Answers = {
  who: ["self"],
  phone: ["iphone"],
  app: ["maker-app"],
  places: ["phone"],
  people: ["nobody"],
  hosting: ["hosted"],
};

interface Setup {
  readonly name: string;
  readonly answers: Answers;
}
const SETUPS: readonly Setup[] = Object.entries(START)
  .flatMap(([start, a]) =>
    Object.entries(INSULIN).flatMap(([insulin, b]) =>
      Object.entries(GLUCOSE).flatMap(([glucose, c]) =>
        Object.entries(MORE).map(([more, d]) => ({
          name: [start, insulin, glucose, more].join(", "),
          answers: { ...ALWAYS, ...a, ...b, ...c, ...d },
        }))
      )
    )
  )
  .filter(({ name }) => {
    const parts = name.split(", ");
    const count = (of: readonly string[]) => parts.filter((part) => of.includes(part)).length;
    return count(ONLY_TOGETHER) !== 1 && count(RARE) < 2;
  });

/** What each account sends to Nocturne. The guide does not see it: it knows only what it asked. */
type Sends = Map<ProductId, ReadonlySet<DataKind>>;
const KINDS: readonly DataKind[] = ["glucose", "insulin", "carbs"];
const isDose = (kind: DataKind) => kind !== "glucose";

class Person {
  /** What the page of each account has, also while the account is off. */
  private readonly switches = new Map<ProductId, ReadonlySet<DataKind>>();

  constructor(
    readonly sends: Sends = new Map(),
    switches: Iterable<[ProductId, ReadonlySet<DataKind>]> = []
  ) {
    for (const [id, kinds] of switches) this.switches.set(id, kinds);
  }

  copy = () => new Person(new Map(this.sends), this.switches);

  private set(id: ProductId, kinds: Iterable<DataKind>): void {
    this.switches.set(id, new Set(kinds));
    if (this.sends.has(id)) this.sends.set(id, new Set(kinds));
  }

  do(step: PlanStep): void {
    const { product: id, kind } = step;
    if (id && kind === "enter-account") {
      const on = keepsOn(step, guide.stepReader.keepsGlucose);
      const isListed = step.leavesOff !== undefined;
      this.set(
        id,
        isListed
          ? KINDS.filter((data) => on.some((type) => syncSwitches()[type]?.goesWith === data))
          : product(id).carries
      );
    }
    if (id && kind === "turn-on-connector") {
      this.sends.set(id, this.switches.get(id) ?? new Set(product(id).carries));
    }
    if (id && /^connect-(?:nightscout-)?in-setup$|^connect-nightscout$/.test(kind)) {
      if (product(id).role === "account") this.sends.set(id, new Set(product(id).carries));
    }
    if (kind === "turn-off-nightscout-connector") {
      this.sends.delete("nightscout");
      for (const { product: account, kinds } of step.turnsOn ?? []) {
        this.set(account, [...(this.switches.get(account) ?? []), ...kinds]);
      }
    }
    guide.finish(step);
  }

  obey({ what, form, step }: StillOn): void {
    switch (form) {
      case "step":
        return this.do(guide.find(step!)!.step);
      case "glucose":
        this.set(what, ["glucose"]);
        return guide.leftGlucoseOn(what);
      case "switches":
        this.set(what, product(what).carries);
        return guide.turnedSwitchesOn(what);
      case "off":
        this.sends.delete(what);
        return guide.turnedOff(what);
      case "later":
    }
  }

  /** Who sends this data. An app sends what its own pump or sensor has while the plan connects it. */
  sources(data: DataKind): ProductId[] {
    const apps = [...guide.connections.connected].filter(
      (id): id is ProductId =>
        id !== "nocturne" &&
        id !== "meter" &&
        product(id).role === "app" &&
        product(id).carries.includes(data)
    );
    const accounts = [...this.sends].filter(([, kinds]) => kinds.has(data)).map(([id]) => id);
    return [...accounts, ...apps];
  }

  /**
   * What breaks the first rule now. During a move, the data of the pump can come through Nightscout
   * and from its own account.
   */
  doubles(): string[] {
    const named = guide.stillOn.filter(({ form }) => form !== "later").map(({ what }) => what);
    return KINDS.filter(isDose).flatMap((data) => {
      const all = this.sources(data);
      // The cards take away all but the one that the plan wants.
      const left = all.filter((id) => !named.includes(id));
      const isMove =
        left.length === 2 &&
        left.includes("nightscout") &&
        guide.moves &&
        !guide.done.includes(NIGHTSCOUT_OFF);
      if (isMove && left.includes(guide.plan.sources.insulin!)) return [];
      const wants = guide.plan.dosesBy;
      const isRight = left.length < 2 && !(wants && all.includes(wants) && !left.includes(wants));
      return all.length < 2 || isRight ? [] : [`${data} from ${[...all].sort().join(" and ")}`];
    });
  }

  /** What breaks the third rule at the end. */
  missing(): string[] {
    const { dosesBy, glucoseBy, chapters } = guide.plan;
    if (chapters.some(({ asks }) => asks.length > 0)) return [];
    const wanted = [
      ["glucose", glucoseBy],
      ["insulin", dosesBy],
      ["carbs", dosesBy],
    ] as const;
    return wanted.flatMap(([data, by]) =>
      by && !this.sources(data).includes(by) ? [`no ${data} from ${by} at the end`] : []
    );
  }
}

const answer = (answers: Answers) => {
  for (const [id, options] of Object.entries(answers) as [QuestionId, string[]][]) {
    if (guide.answers[id]?.join() !== options.join()) guide.answer(id, options);
  }
  guide.reachMap();
};

/** Follows each card and each step to the end, and returns what broke a rule. */
function follow(person: Person, turnsNightscoutOff: boolean, most = 150): string[] {
  const wrong: string[] = [];
  const obeyCards = () => {
    for (let card = guide.stillOn[0], n = 0; card && n < 9; card = guide.stillOn[n], n++) {
      const had = person.sources("glucose");
      person.obey(card);
      if (had.length > 0 && person.sources("glucose").length === 0) {
        wrong.push(`the card for ${card.what} stops the only glucose`);
      }
    }
  };
  obeyCards();
  for (let n = 0; n < most; n++) {
    obeyCards();
    const last = guide.plan.chapters.find(({ id }) => id === "turn-off-nightscout");
    const isLeft = last?.steps.some((step) => !guide.isDone(step)) === true;
    const chapter = guide.next ?? (turnsNightscoutOff && isLeft ? last : undefined);
    if (!chapter) break;
    const step = guide.nextStep(chapter);
    if (!step || guide.isDone(step)) {
      // It has only a question, and the person leaves it for later.
      guide.aside = [...guide.aside, chapter.id];
      continue;
    }
    const comesBack = connectsNightscout(step) && guide.done.includes(NIGHTSCOUT_OFF);
    person.do(step);
    // Here the card must come before the step, and not only after it.
    const beside = person.sources("insulin").filter((id) => id !== guide.plan.sources.insulin);
    if (comesBack && beside.length > 1) wrong.push(`${beside.join(" and ")}, after ${step.id}`);
    wrong.push(...person.doubles().map((double) => `${double}, after ${step.id}`));
  }
  if (most > 0) wrong.push(...person.missing());
  return wrong;
}

const countOfChanges = (a: Setup, b: Setup) => {
  const [one, two] = [a, b].map(({ name }) => name.split(", "));
  return one.filter((part, index) => part !== two[index]).length;
};

describe("a person who follows the guide, changes the answers, and follows it again", () => {
  afterEach(() => guide.clear());

  const from = SETUPS.flatMap((setup) =>
    (/^(?:nightscout|both)/.test(setup.name) ? [true, false] : [true]).map(
      (turnsNightscoutOff) => [setup.name, turnsNightscoutOff, setup] as const
    )
  );

  it.each(from)("%s (Nightscout off: %s)", (_name, turnsNightscoutOff, setup) => {
    guide.clear();
    answer(setup.answers);
    const person = new Person();
    const wrong = follow(person, turnsNightscoutOff).map((what) => `at first: ${what}`);
    const { answers } = guide;
    const saved = JSON.stringify({ answers, open: [], done: guide.done, aside: [], mapped: true });

    for (const change of SETUPS) {
      const count = countOfChanges(setup, change);
      if (count === 0 || count > 2) continue;
      if (count === 1 && setup.answers.start !== change.answers.start) {
        // The person does what the cards say, and then goes back without a step.
        guide.adopt(JSON.parse(saved));
        answer({ ...change.answers, hosting: setup.answers.hosting });
        const undecided = person.copy();
        const only = follow(undecided, turnsNightscoutOff, 0);
        answer(setup.answers);
        only.push(...follow(undecided, turnsNightscoutOff));
        wrong.push(...only.map((what) => `to ${change.name} without a step: ${what}`));
      }
      guide.adopt(JSON.parse(saved));
      const { hosting } = setup.answers;
      answer({ ...change.answers, hosting });
      const next = person.copy();
      const now = next.doubles().map((double) => `${double}, and no card`);
      const then = follow(next, turnsNightscoutOff);
      // The link to another device must keep what is on. It is slow, so not for each change.
      if (count === 1) guide.adopt(readCopy(copyFragment(guide))!);
      answer(setup.answers);
      const back = follow(next, turnsNightscoutOff).map((what) => `and back: ${what}`);
      wrong.push(...[...now, ...then, ...back].map((what) => `to ${change.name}: ${what}`));
    }
    expect(wrong).toEqual([]);
  });
});
