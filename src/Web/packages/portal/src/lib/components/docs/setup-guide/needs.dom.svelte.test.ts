import { afterEach, beforeEach, describe, expect, it } from "vitest";
import { close, show, text } from "#lib/test-stubs/guide-screen.js";
import { guide } from "./guide.svelte.js";
import { planFor, type Chapter, type PlanStep, type Selections } from "./plan.js";
import PlanMap from "./PlanMap.svelte";
import { PRODUCTS, product, type ProductId } from "./products.js";
import StepScreen from "./StepScreen.svelte";
import { chapterNeeds, stepLimits, stepNeeds } from "./steps.svelte.js";
import { limitText, needText } from "./text.svelte.js";
import type { Answers, QuestionId } from "./types.js";

const HOME: Answers = {
  start: ["new"],
  glucose: ["dexcom-g7"],
  insulin: ["none"],
  places: ["phone", "home"],
  people: ["nobody"],
  more: ["nothing"],
  hosting: ["hosted"],
};

beforeEach(() => guide.clear());
afterEach(close);

function plan(answers: Answers) {
  for (const [id, options] of Object.entries(answers)) guide.answer(id as QuestionId, options);
  guide.reachMap();
}

/** The screens of the product that have a list, with what the list says. */
function lists(id: ProductId): string[] {
  return guide.plan.chapters
    .flatMap(({ steps }) => steps)
    .filter((step) => step.product === id)
    .flatMap((step) => {
      show(StepScreen, { place: guide.find(step.id)!, stuck: false });
      return text().includes("What you need") ? [text()] : [];
    });
}

describe("Sugarmate and Home Assistant", () => {
  it.each([[["sugarmate"]], [["sugarmate", "homeassistant"]]])(
    "have no list for Sugarmate, with %j",
    (displays) => {
      plan({ ...HOME, displays });
      expect(guide.plan.chapters.at(-1)!.steps[0].product).toBe("sugarmate");
      expect(lists("sugarmate")).toEqual([]);
    }
  );

  it("have the version on the first step of Home Assistant only, and by its name on the map", () => {
    plan({ ...HOME, displays: ["sugarmate", "homeassistant"] });
    const shown = lists("homeassistant");
    expect(shown).toHaveLength(1);
    expect(shown[0]).toContain("Or an older version with HACS");
    for (const { id, steps } of guide.plan.chapters) {
      if (id !== "followers") for (const step of steps) guide.finish(step);
    }
    show(PlanMap, {});
    expect(text()).toContain("For Home Assistant: Home Assistant 2026.11 or later");
  });
});

describe("each two products in one part", () => {
  const G7 = { sensor: "dexcom-g7", pump: "none" } as const;
  /** Alerts after the first one have a part of their own, so two of them there need a third. */
  const BASES: Selections[] = [
    { ...G7, start: "new", hosting: "hosted" },
    { ...G7, start: "new", hosting: "self-hosted", products: ["webhook"] },
    { ...G7, start: "nightscout", hosting: "self-hosted" },
    {
      start: "nightscout",
      hosting: "hosted",
      sensor: "dexcom-g7",
      pump: "tslim-x2",
      system: "loop",
    },
  ];
  const ids = PRODUCTS.map(({ id }) => id);
  const parts = BASES.flatMap((base) =>
    ids.flatMap((a) =>
      ids
        .filter((b) => b !== a)
        .flatMap((b) => planFor({ ...base, products: [...(base.products ?? []), a, b] }).chapters)
        .filter(({ steps }) => new Set(steps.flatMap((step) => step.product ?? [])).size > 1)
    )
  );
  const others = ({ steps }: Chapter, step: PlanStep) =>
    [...new Set(steps.flatMap((other) => other.product ?? []))]
      .filter((id) => id !== step.product)
      .map((id) => product(id));
  /** All wrong steps of all plans at once, because a separate check for each takes long. */
  const wrong = (isWrong: (step: PlanStep, chapter: Chapter) => boolean) => [
    ...new Set(
      parts.flatMap((chapter) =>
        chapter.steps
          .filter((step) => isWrong(step, chapter))
          .map(({ id }) => `${chapter.id}: ${id}`)
      )
    ),
  ];
  const own = (step: PlanStep) => (step.product ? product(step.product) : undefined);

  it("are in the parts that can hold more than one", () => {
    const found = new Set(parts.map(({ id }) => id));
    expect([...found]).toEqual(
      expect.arrayContaining(["followers", "more-data", "more-alerts", "server"])
    );
  });

  it("never show a need of the other one", () => {
    const says = (step: PlanStep, chapter: Chapter) =>
      stepNeeds(step, chapter).flatMap(({ needs }) => needs);
    expect(
      wrong((step, chapter) => {
        const said = says(step, chapter);
        return others(chapter, step).some(({ name, needs }) =>
          needs.some(
            (need) => said.includes(needText(need, name)) && !own(step)?.needs.includes(need)
          )
        );
      })
    ).toEqual([]);
  });

  it("show each need one time, below the name of its product on the map", () => {
    const lost = parts.filter((chapter) => {
      const onMap = chapterNeeds(chapter).filter(({ of }) => of);
      const onSteps = chapter.steps.flatMap((step) => stepNeeds(step, chapter));
      return (
        JSON.stringify(onSteps.map(({ needs }) => needs)) !==
          JSON.stringify(onMap.map(({ needs }) => needs)) ||
        onMap.some(({ of, needs }) => {
          const known = PRODUCTS.find(({ name }) => name === of);
          return !needs.every((said) =>
            known?.needs.some((need) => said === needText(need, known.name))
          );
        })
      );
    });
    expect([...new Set(lost.map(({ id }) => id))]).toEqual([]);
  });

  it("never show a limit of the other one", () => {
    expect(
      wrong((step, chapter) => {
        const said = stepLimits(step, chapter);
        return others(chapter, step).some(({ limits }) =>
          limits.some(
            (limit) => said.includes(limitText(limit)) && !own(step)?.limits.includes(limit)
          )
        );
      })
    ).toEqual([]);
  });
});
