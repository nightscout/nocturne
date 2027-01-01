import { afterEach, describe, expect, it } from "vitest";
import type { DataKind } from "@nocturne/app/constants/setup-sources";
import { guide } from "./guide.svelte.js";
import { NIGHTSCOUT_OFF, type PlanStep } from "./plan.js";
import { product, type ProductId } from "./products.js";
import { keepsOn, syncSwitches } from "./steps.svelte.js";
import type { StillOn } from "./still-on.js";
import type { Answers, QuestionId } from "./types.js";

/*
 * A person follows the guide to the end, changes the answers, and follows it again. Two rules hold in
 * each state:
 *
 * - No two sources send the insulin or the carbs, unless a card says what to do about it first.
 * - Nothing asks the person to turn off the only source of the glucose.
 */

const START: Readonly<Record<string, Answers>> = {
  new: { start: ["new"] },
  nightscout: { start: ["nightscout"] },
};
const INSULIN: Readonly<Record<string, Answers>> = {
  pen: { insulin: ["pen"] },
  tslim: { insulin: ["pump"], pump: ["tslim-x2"], runner: ["Control-IQ"] },
};
const GLUCOSE: Readonly<Record<string, Answers>> = {
  g7: { glucose: ["dexcom-g7"] },
  onePlus: { glucose: ["dexcom-one-plus"] },
};
const MORE: Readonly<Record<string, Answers>> = {
  nothing: { more: ["nothing"] },
  gluroo: { more: ["gluroo"] },
  tidepool: { more: ["tidepool"] },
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
const SETUPS: readonly Setup[] = Object.entries(START).flatMap(([start, a]) =>
  Object.entries(INSULIN).flatMap(([insulin, b]) =>
    Object.entries(GLUCOSE).flatMap(([glucose, c]) =>
      Object.entries(MORE).map(([more, d]) => ({
        name: [start, insulin, glucose, more].join(", "),
        answers: { ...ALWAYS, ...a, ...b, ...c, ...d },
      }))
    )
  )
);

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
      // The step has a sentence for a person whose Nightscout connection is off already.
      const isOff = guide.done.includes(NIGHTSCOUT_OFF);
      const leavesOff = step.leavesOff?.filter((each) => !(isOff && each.untilNightscoutIsOff));
      const on = keepsOn({ ...step, leavesOff }, guide.stepReader.keepsGlucose);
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

  obey({ what, doses, glucose, step }: StillOn): void {
    const place = step === undefined ? undefined : guide.find(step);
    if (place) this.do(place.step);
    else if (glucose && doses) {
      this.set(what, ["glucose"]);
      guide.leftGlucoseOn(what);
    } else if (!glucose) {
      this.sends.delete(what);
      guide.turnedOff(what);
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

  /** Two sources of the doses. During a move, the data of the pump comes through Nightscout too. */
  doubles(): string[] {
    return KINDS.filter(isDose).flatMap((data) => {
      const all = this.sources(data);
      const own = guide.moves ? all.filter((id) => id !== "nightscout") : all;
      const isOfMove = own.length === 1 && product(own[0]).id === guide.plan.sources.insulin;
      return all.length > 1 && !(own.length < all.length && isOfMove)
        ? [`${data} from ${all.sort().join(" and ")}`]
        : [];
    });
  }
}

const answer = (answers: Answers) => {
  for (const [id, options] of Object.entries(answers)) guide.answer(id as QuestionId, options);
  guide.reachMap();
};

/** Follows each card and each step to the end, and returns what broke a rule. */
function follow(person: Person, turnsNightscoutOff: boolean): string[] {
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
  for (let n = 0; n < 150; n++) {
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
    person.do(step);
    for (const double of person.doubles()) {
      const isSaid = guide.stillOn.some(({ what }) => double.includes(what));
      if (!isSaid) wrong.push(`${double}, after ${step.id}`);
    }
  }
  return wrong;
}

const countOfChanges = (a: Setup, b: Setup) => {
  const [one, two] = [a, b].map(({ name }) => name.split(", "));
  return one.filter((part, index) => part !== two[index]).length;
};

describe("a person who follows the guide, changes the answers, and follows it again", () => {
  afterEach(() => guide.clear());

  const from = SETUPS.flatMap((setup) =>
    (setup.name.startsWith("nightscout") ? [true, false] : [true]).map(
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
      guide.adopt(JSON.parse(saved));
      answer(change.answers);
      const next = person.copy();
      const now = next
        .doubles()
        .filter((double) => !guide.stillOn.some(({ what }) => double.includes(what)))
        .map((double) => `${double}, and no card`);
      const then = follow(next, turnsNightscoutOff);
      wrong.push(...[...now, ...then].map((what) => `to ${change.name}: ${what}`));
    }
    expect(wrong).toEqual([]);
  });
});
