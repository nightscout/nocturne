import { formatList } from "@nocturne/app/utils/formatting";
import type { Misfit } from "./answers.js";
import { otherPhoneText, phoneReason, type PhoneReason } from "./text.svelte.js";

export interface PhoneNote {
  readonly reason: PhoneReason;
  /** Which apps do not fit. */
  readonly text: string;
}

export function noteOf(options: readonly { title: string }[], reason: PhoneReason): PhoneNote {
  const names = [...new Set(options.map(({ title }) => title))];
  return { reason, text: otherPhoneText(formatList(names), names.length > 1, reason) };
}

/** One note for each answer about a phone that some of the apps do not fit. */
export const misfitNotes = (misfits: readonly Misfit[], helps?: boolean): PhoneNote[] =>
  (["phone", "viewer"] as const).flatMap((about) => {
    const apps = misfits.filter((misfit) => misfit.about === about);
    const [first] = apps;
    if (!first) return [];
    const options = apps.map(({ option }) => option);
    return [noteOf(options, { about, phone: first.phone, helps })];
  });

/** The same notes in one text. */
export const misfitText = (misfits: readonly Misfit[], helps?: boolean): string =>
  misfitNotes(misfits, helps)
    .map(({ reason, text }) => `${phoneReason(reason)} ${text}`)
    .join(" ");
