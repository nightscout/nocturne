import { lateSignIn } from "./late-sign-in.svelte";

let codesOnScreen = 0;

/**
 * Marks recovery codes as on screen until the returned function runs. Codes are shown nowhere else
 * and never stored, so a reload while they show loses them.
 */
export function registerCodesOnScreen(): () => void {
  codesOnScreen++;
  let registered = true;
  return () => {
    if (!registered) return;
    registered = false;
    codesOnScreen--;
  };
}

/** Whether a reload now would lose recovery codes on screen or a held recovery enrolment address. */
export function holdsUnsavedSignIn(): boolean {
  return codesOnScreen > 0 || lateSignIn.waiting;
}
