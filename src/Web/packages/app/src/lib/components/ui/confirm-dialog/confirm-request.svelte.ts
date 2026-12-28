export interface ConfirmQuestion {
  title: string;
  description?: string;
  confirmLabel: string;
  /** Colours the confirm button as a destructive action. */
  destructive?: boolean;
}

/** A question a handler waits for the answer of, shown by the `ConfirmRequestDialog` that holds it. */
export class ConfirmRequest {
  open = $state(false);
  /** Kept after the answer, so the dialog does not empty while it closes. */
  question = $state.raw<ConfirmQuestion | null>(null);
  #settle: ((confirmed: boolean) => void) | null = null;

  /**
   * Resolves true once the person confirms, false when they close the dialog or another question
   * takes its place.
   */
  ask(question: ConfirmQuestion): Promise<boolean> {
    this.#settle?.(false);
    this.question = question;
    this.open = true;
    return new Promise((resolve) => {
      this.#settle = resolve;
    });
  }

  settle(confirmed: boolean): void {
    this.open = false;
    const settle = this.#settle;
    this.#settle = null;
    settle?.(confirmed);
  }
}
