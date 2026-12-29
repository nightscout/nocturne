import type { SetupGuide } from "./guide.svelte.js";
import type { Chapter, PlanStep } from "./plan.js";
import { product } from "./products.js";
import { stepText } from "./steps.svelte.js";
import { formatList } from "@nocturne/app/utils/formatting";

/**
 * The text for "Copy my question". It is built from the plan and the selected options, and read as if
 * the person gave no name. Nothing that a person types can get into it: no name, no address of a
 * site, and nothing from a search.
 */
export function questionText(
  guide: SetupGuide,
  chapter: Chapter,
  step: PlanStep,
  tried: readonly string[]
): string {
  const text = stepText(step, chapter.id, {
    ...guide.stepReader,
    asker: { self: guide.reading.asker.self, name: "" },
  });
  const { sensor, pump, system, hosting, start } = guide.reading.selections;
  const chosen = (id: "glucose" | "phone" | "pump" | "runner") =>
    formatList(guide.selected(id).map(({ title }) => title));
  const facts = [
    sensor && `Glucose: ${chosen("glucose")}`,
    guide.stepReader.phone && `Phone: ${chosen("phone")}`,
    pump && pump !== "none" && `Pump: ${chosen("pump")}`,
    system && `What runs the pump: ${chosen("runner")}`,
    step.product && `This step is about: ${product(step.product).name}`,
    start === "nightscout" && "Nightscout: yes",
    hosting && (hosting === "hosted" ? "Nocturne: with a provider" : "Nocturne: on my own server"),
  ].filter((fact) => typeof fact === "string");
  return [
    "I use the Nocturne setup guide and I need help with one step.",
    "",
    `Step: ${text.title}`,
    `When it works, I see: ${text.sees}`,
    ...(tried.length > 0 ? [`I already read the help for: ${formatList(tried)}`] : []),
    "",
    "My setup:",
    ...facts.map((fact) => `- ${fact}`),
    "",
    "What I see: ",
  ].join("\n");
}
