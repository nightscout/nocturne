import { untrack } from "svelte";
import { browser } from "$app/env";
import { page } from "$app/state";
import type { RemoteQuery } from "$app/server";
import type { Read } from "#lib/hooks/report-range-read.js";
import { openingKey, type PageOpening } from "#lib/reports/opening.js";
import {
  arrivesWithDocument,
  isNewDocument,
  type DocumentPulse,
} from "#lib/utils/served-with-document.js";
import { takeOnce } from "#lib/utils/take-once.js";

/** The answers a query waits for, by {@link openingKey}: a page that opens meanwhile waits too. */
// eslint-disable-next-line svelte/prefer-svelte-reactivity -- a registry; what renders reads the answer's own state
const awaited = new Map<string, SentAnswer>();

/**
 * One answer on its way, handed to the page's own query, which then holds it as its own.
 *
 * Kit asks as soon as a query's state is read, unless the query has a value. So the query holds
 * `undefined` as its value while the answer is on its way: that asks nothing, and shows when
 * something else, such as `refreshAll`, has read the query again or given it a value. That is newer
 * than the answer, which is then dropped. Until then, read the query through {@link into} only.
 */
class SentAnswer {
  #key: string;
  #waiting = $state(true);
  #held = $state(false);
  #answer: Promise<unknown>;
  #pulse: DocumentPulse;
  #handed = false;

  constructor(key: string, answer: Promise<unknown>, pulse: DocumentPulse) {
    this.#key = key;
    this.#answer = answer;
    this.#pulse = pulse;
  }

  #end() {
    this.#waiting = false;
    awaited.delete(this.#key);
  }

  async #hand<T>(query: RemoteQuery<T>) {
    // A query cannot be written while a derived reads it.
    await Promise.resolve();
    if (!this.#waiting) return;
    if (query.ready) return this.#end();
    // eslint-disable-next-line @typescript-eslint/consistent-type-assertions -- `into` never shows it
    query.set(undefined as T);
    this.#held = true;

    const value = await arrivesWithDocument(this.#answer, this.#pulse);
    if (!this.#waiting) return;
    if (!isNewer(query)) {
      // eslint-disable-next-line @typescript-eslint/consistent-type-assertions -- the server asked the same query
      if (value != null) query.set(value as T);
      else void query.refresh();
    }
    this.#end();
  }

  into<T>(query: RemoteQuery<T>): Read<T> {
    if (!this.#waiting) return query;
    if (!this.#handed) {
      this.#handed = true;
      awaited.set(this.#key, this);
      void this.#hand(query);
    }
    // Getters, so a component may hold the read for its whole life as it may hold a query.
    const waiting = () => this.#waiting && !(this.#held && isNewer(query));
    return {
      get loading() {
        return waiting() || query.loading;
      },
      get error() {
        return waiting() ? undefined : query.error;
      },
      get current() {
        return waiting() ? undefined : query.current;
      },
      refresh: () => {
        this.#end();
        return query.refresh();
      },
    };
  }
}

/** Whether a query that held no value was read again or given one. */
function isNewer(query: RemoteQuery<unknown>): boolean {
  return query.loading || query.error !== undefined || query.current !== undefined;
}

export interface DocumentAnswers {
  /**
   * `query`, which asks for itself only what the document does not bring. An answer the first call
   * does not ask for is never used: by a later one it can be out of date.
   */
  over: <A extends object, T>(
    name: string,
    query: (arg: A) => RemoteQuery<T>
  ) => (arg: A) => Read<T>;
  /** The answer to a read the page makes itself, null when none comes. */
  take: <T>(name: string, arg?: object) => Promise<T | null>;
}

/**
 * The answers `startPageOpening` sent behind the document, for the page that opens with it. Each is
 * used once, and none of an old document is. Call while the page initialises.
 */
export function documentAnswers(): DocumentAnswers {
  const opening = untrack((): PageOpening | null => {
    const sent: PageOpening | null | undefined = browser ? page.data.opening : null;
    return isNewDocument(sent?.servedAt) ? takeOnce(sent) : null;
  });
  const answers: Record<string, Promise<unknown> | undefined> = { ...opening?.answers };
  const sent: Record<string, SentAnswer | undefined> = {};
  /** By the query's name, the key it was first asked with, or none when that was long after. */
  const firstAsked: Record<string, string | undefined> = {};
  if (opening) {
    for (const [key, answer] of Object.entries(opening.answers)) {
      sent[key] = new SentAnswer(key, answer, opening.pulse);
    }
  }

  return {
    over: (name, query) => (arg) => {
      const key = openingKey(name, arg);
      if (!(name in firstAsked)) {
        firstAsked[name] = isNewDocument(opening?.servedAt) ? key : undefined;
      }
      const answer = firstAsked[name] === key ? (sent[key] ?? awaited.get(key)) : awaited.get(key);
      return answer?.into(query(arg)) ?? query(arg);
    },
    take: async <T>(name: string, arg?: object) => {
      const key = openingKey(name, arg);
      const answer = answers[key];
      answers[key] = undefined;
      // eslint-disable-next-line @typescript-eslint/consistent-type-assertions -- the server asked the same query
      return answer ? ((await arrivesWithDocument(answer, opening?.pulse)) as T | null) : null;
    },
  };
}
