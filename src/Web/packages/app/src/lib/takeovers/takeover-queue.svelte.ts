import { getContext, setContext, tick, untrack } from "svelte";

/** A surface that opens itself and takes focus. */
export type TakeoverId = "coach" | "wrapped";

/** Something on screen that nothing new may open over. */
export type TakeoverHold = "critical-alert" | "import-notice";

/**
 * Lower opens first. The tour explains the page the person is on, so it goes ahead of an
 * announcement that can be read at any time.
 */
const RANK: Record<TakeoverId, number> = { coach: 1, wrapped: 2 };

/**
 * The surfaces that open by themselves at most once per session. The coach is not one: a page's
 * tour belongs to the page, and a later page's tour still shows.
 */
const ANNOUNCEMENTS: ReadonlySet<TakeoverId> = new Set(["wrapped"]);

/**
 * Surfaces a hold pauses while they are open. The coach's tips draw at the top of the page and would
 * cover the hold; a dialog stays, under a critical alert's top layer.
 */
const PAUSED_BY_HOLD: ReadonlySet<TakeoverId> = new Set(["coach"]);

/** How long the queue waits for a surface to say whether it has something to show. */
export const TAKEOVER_DEADLINE_MS = 5000;

/** The surface that used this session's automatic opening. */
export const TAKEOVER_SESSION_KEY = "nocturne:takeovers:session";

const CONTEXT_KEY = Symbol("nocturne:takeover-queue");

/** How a deferred surface is offered in the notification tray. */
export interface TakeoverOffer {
  title: string;
  description: string;
  open: () => void;
  dismiss: () => void;
}

export interface TakeoverRequest {
  id: TakeoverId;
  /**
   * Whether the surface has something to show: undefined while it has not loaded what it needs to
   * know, which holds back every surface ranked below it until {@link TAKEOVER_DEADLINE_MS}.
   */
  wants: () => boolean | undefined;
  /** How it is offered while deferred. */
  offer?: () => TakeoverOffer | undefined;
}

export interface TakeoverSlot {
  /** Whether the surface may be on screen now. */
  readonly granted: boolean;
  /** Whether it has something to show but this session's automatic opening is used. */
  readonly deferred: boolean;
}

function readSession(): TakeoverId | null {
  try {
    const value = globalThis.sessionStorage?.getItem(TAKEOVER_SESSION_KEY);
    return value === "coach" || value === "wrapped" ? value : null;
  } catch {
    return null;
  }
}

function writeSession(id: TakeoverId): void {
  try {
    globalThis.sessionStorage?.setItem(TAKEOVER_SESSION_KEY, id);
  } catch {
    // Storage unavailable: the limit then holds for this page load only.
  }
}

function focusedElement(): HTMLElement | null {
  const active = globalThis.document?.activeElement;
  return active instanceof HTMLElement && active !== document.body ? active : null;
}

/**
 * Lets one self-opening surface on screen at a time, in {@link RANK} order, and the announcements
 * open by themselves once per session.
 *
 * A surface is open from its grant until its `wants` reads false; nothing pre-empts it. Focus is
 * left to the surface while it is open. When it closes with nothing to follow and focus has fallen
 * to the page body, focus goes back to where it was before the grant, else to the main content.
 */
export class TakeoverQueue {
  #requests = $state.raw<readonly TakeoverRequest[]>([]);
  #holds = $state.raw<readonly symbol[]>([]);
  #open = $state<TakeoverId | null>(null);
  #expired = $state(false);
  #spent = $state<TakeoverId | null>(readSession());
  #returnFocus: HTMLElement | null = null;
  #onboardingComplete: () => boolean;

  #ordered = $derived([...this.#requests].sort((a, b) => RANK[a.id] - RANK[b.id]));

  /** The surface that would get the floor if it were free. */
  #next = $derived.by((): TakeoverId | null => {
    if (this.#holds.length > 0 || !this.#onboardingComplete()) return null;
    for (const request of this.#ordered) {
      const wants = request.wants();
      if (wants === undefined) {
        if (this.#expired) continue;
        return null;
      }
      if (wants && !this.#limited(request.id)) return request.id;
    }
    return null;
  });

  /** Call while a component initialises: it starts effects owned by that component. */
  constructor(options: { onboardingComplete: () => boolean }) {
    this.#onboardingComplete = options.onboardingComplete;

    $effect(() => {
      const timer = setTimeout(() => (this.#expired = true), TAKEOVER_DEADLINE_MS);
      return () => clearTimeout(timer);
    });

    $effect.pre(() => this.#sync());
  }

  /** Registers a surface for as long as the calling component lives. Call while it initialises. */
  request(request: TakeoverRequest): TakeoverSlot {
    $effect(() => {
      this.#requests = untrack(() => [...this.#requests, request]);
      return () => {
        this.#requests = untrack(() => this.#requests.filter((r) => r !== request));
      };
    });

    const granted = () => this.#open === request.id && !(PAUSED_BY_HOLD.has(request.id) && this.#holds.length > 0);
    const deferred = () => this.#isDeferred(request);
    return {
      get granted() {
        return granted();
      },
      get deferred() {
        return deferred();
      },
    };
  }

  /** Keeps anything new from opening, and pauses the coach, until the returned function is called. */
  hold(reason: TakeoverHold): () => void {
    const token = Symbol(reason);
    this.#holds = [...untrack(() => this.#holds), token];
    return () => {
      this.#holds = untrack(() => this.#holds).filter((held) => held !== token);
    };
  }

  /** The deferred surfaces, as they are offered in the notification tray. */
  get waiting(): readonly (TakeoverOffer & { id: TakeoverId })[] {
    return this.#ordered.flatMap((request) => {
      const offer = this.#isDeferred(request) ? request.offer?.() : undefined;
      return offer ? [{ ...offer, id: request.id }] : [];
    });
  }

  #limited(id: TakeoverId): boolean {
    return ANNOUNCEMENTS.has(id) && this.#spent !== null && this.#spent !== id;
  }

  #isDeferred(request: TakeoverRequest): boolean {
    return this.#open !== request.id && this.#limited(request.id) && request.wants() === true;
  }

  #sync(): void {
    const open = untrack(() => this.#open);
    if (open) {
      const request = this.#requests.find((r) => r.id === open);
      if (request && request.wants() !== false) return;
      this.#open = null;
    }

    const next = this.#next;
    if (next) {
      if (!open) this.#returnFocus = focusedElement();
      this.#open = next;
      if (untrack(() => this.#spent) === null) {
        this.#spent = next;
        writeSession(next);
      }
    } else if (open) {
      const target = this.#returnFocus;
      this.#returnFocus = null;
      void tick().then(() => {
        if (focusedElement() || untrack(() => this.#open)) return;
        const fallback = target?.isConnected ? target : document.getElementById("main-content");
        fallback?.focus({ preventScroll: true });
      });
    }
  }
}

/** Creates the queue for the authenticated shell and puts it in context. */
export function createTakeoverQueue(options: { onboardingComplete: () => boolean }): TakeoverQueue {
  return setContext(CONTEXT_KEY, new TakeoverQueue(options));
}

/** The shell's queue, or undefined where there is none (a guest, a public share, a test). */
export function getTakeoverQueue(): TakeoverQueue | undefined {
  return getContext<TakeoverQueue | undefined>(CONTEXT_KEY);
}
