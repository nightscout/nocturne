import type { SetupGuide } from "./guide.svelte.js";
import type { Chapter, PlanStep } from "./plan.js";
import { product } from "./products.js";
import { stepText } from "./steps.svelte.js";
import { formatList } from "@nocturne/app/utils/formatting";

/**
 * The text for "Copy my question". It is built from the titles and results of the steps and from
 * the selected options, and none of these ever has a name in it. What a person types does not get
 * here.
 */
export function questionText(
  guide: SetupGuide,
  chapter: Chapter,
  step: PlanStep,
  tried: readonly string[]
): string {
  const text = stepText(step, chapter.id, guide.stepReader);
  const { sensor, pump, system, hosting, start } = guide.reading.selections;
  const chosen = (id: "glucose" | "phone" | "pump" | "runner" | "viewer") =>
    formatList(guide.selected(id).map(({ title }) => title));
  const facts = [
    sensor && `Glucose: ${chosen("glucose")}`,
    guide.stepReader.phone && `Phone: ${chosen("phone")}`,
    guide.answered("viewer") && `Phone to see the glucose: ${chosen("viewer")}`,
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
