/**
 * A choice that a reader makes on the docs pages, which then show only what fits it. It is kept in
 * the browser's storage and shared by every page.
 *
 * The portal is prerendered, so the choice is unknown during the build and for a reader without
 * JavaScript. Until there is one, every page shows the content for each value.
 */
export class DocsChoice<T extends string> {
  readonly #key: string;
  readonly #values: readonly T[];
  readonly #suggest: () => T | null;

  current = $state<T | null>(null);
  /** The page runs in a browser and has read the stored choice. */
  started = $state(false);

  /** `suggest` gives the value for a reader who did not choose. It is used, and not stored. */
  constructor(key: string, values: readonly T[], suggest: () => T | null = () => null) {
    this.#key = key;
    this.#values = values;
    this.#suggest = suggest;
  }

  #valueOf(text: string | null): T | null {
    return this.#values.find((value) => value === text) ?? null;
  }

  /** Whether content for these values is shown. Content for no value in particular always is. */
  shows(values: T | readonly T[] | undefined): boolean {
    if (values === undefined || this.current === null) return true;
    return typeof values === "string" ? values === this.current : values.includes(this.current);
  }

  choose(text: string): void {
    const value = this.#valueOf(text);
    if (!value) return;
    this.current = value;
    try {
      localStorage.setItem(this.#key, value);
    } catch {
      // Storage is blocked. The choice holds for this page load.
    }
  }

  /** Browser only. */
  start(): void {
    if (this.started) return;
    let stored: string | null = null;
    try {
      stored = localStorage.getItem(this.#key);
    } catch {
      // See choose.
    }
    this.current ??= this.#valueOf(stored) ?? this.#suggest();
    this.started = true;
  }
}
