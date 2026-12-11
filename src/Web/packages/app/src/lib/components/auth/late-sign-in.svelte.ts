import { invalidate } from "$app/navigation";
import { SHELL_DATA_KEY } from "#lib/constants/shell-data.js";

/**
 * A sign-in result that outlived its form: the person left the login page, or closed the confirm
 * dialog, while the request was in flight. The page the person is on now is not the form's to
 * leave, so nothing here navigates. {@link LateSignInDialog}, mounted once in the root layout, shows
 * what waits.
 *
 * A late sign-in has its session cookies already, so it refreshes only the shell's data, which
 * carries the session and the handed-off flag. Invalidating every load could start a redirect in
 * the current page's own load.
 *
 * First recovery codes are shown nowhere else, so each set waits until the person saves it, in the
 * order the sign-ins landed.
 *
 * A spent recovery code holds a recovery session that allows only an enrolment, so its address
 * waits as a link for the person to follow.
 */
class LateSignIn {
  #codeSets = $state<string[][]>([]);
  recoveryEnrolment = $state<string | null>(null);

  /** The oldest set of first recovery codes the person has not saved yet. */
  get recoveryCodes(): readonly string[] {
    return this.#codeSets[0] ?? [];
  }

  get waiting(): boolean {
    return this.#codeSets.length > 0 || this.recoveryEnrolment !== null;
  }

  async land(recoveryCodes: readonly string[]): Promise<void> {
    if (recoveryCodes.length > 0) this.#codeSets.push([...recoveryCodes]);
    await invalidate(SHELL_DATA_KEY);
  }

  /** The person saved the codes on screen. */
  dismiss(): void {
    this.#codeSets = this.#codeSets.slice(1);
  }

  holdRecoveryEnrolment(address: string): void {
    this.recoveryEnrolment = address;
  }

  dismissRecoveryEnrolment(): void {
    this.recoveryEnrolment = null;
  }
}

export const lateSignIn = new LateSignIn();
