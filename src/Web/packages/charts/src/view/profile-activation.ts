import { formatPercent } from "@nocturne/ui/percent";
import type { DisplaySpan } from "./chart-data-view.svelte.js";
import type { ProfileActivationDto } from "../dto.js";

/** "Rhys", "Rhys 110%", "Rhys 110% +1h": the profile with the percentage and shift it runs at. */
function profileActivationLabel(
  activation: ProfileActivationDto | null | undefined,
  locale: string
): string | undefined {
  if (!activation?.baseProfileName) return undefined;
  const parts = [activation.baseProfileName];
  if (activation.percentage != null && activation.percentage !== 100)
    parts.push(formatPercent(activation.percentage, locale, { digits: "typed" }));
  if (activation.timeshiftHours)
    parts.push(`${activation.timeshiftHours > 0 ? "+" : ""}${activation.timeshiftHours}h`);
  return parts.join(" ");
}

/** What a profile span is called: its activation's label, else the state it names. */
export function profileSpanName(span: DisplaySpan, locale: string): string {
  return profileActivationLabel(span.profileActivation, locale) ?? span.state ?? "";
}
