import { untrack } from "svelte";
import { browser } from "$app/env";
import { page } from "$app/state";
import type { RemoteQuery } from "$app/server";
import type { Read } from "#lib/hooks/report-range-read.js";
import { openingKey, type PageOpening } from "#lib/reports/opening.js";
import { arrivesWithDocument, isNewDocument } from "#lib/utils/served-with-document.js";
import { takeOnce } from "#lib/utils/take-once.js";

/** One answer on its way, handed to the page's own query, which then holds it as its own. */
class SentAnswer {
  #waiting = $state(true);
  #answer: Promise<unknown>;
  #handed = false;

  constructor(answer: Promise<unknown>) {
    this.#answer = answer;
  }

  into<T>(query: RemoteQuery<T>): Read<T> {
    if (!this.#waiting) return query;
    if (!this.#handed) {
      this.#handed = true;
      void arrivesWithDocument(this.#answer).then((value) => {
        if (!this.#waiting) return;
        // eslint-disable-next-line @typescript-eslint/consistent-type-assertions -- the server asked the same query
        if (value != null) query.set(value as T);
        // The document can bring the failure of the server's read as the query's own.
        else if (query.error) void query.refresh();
        this.#waiting = false;
      });
    }
    // Getters, so a component may hold the read for its whole life as it may hold a query.
    const waiting = () => this.#waiting;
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
        this.#waiting = false;
        return query.refresh();
      },
    };
  }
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
  for (const [key, answer] of Object.entries(opening?.answers ?? {})) {
    sent[key] = new SentAnswer(answer);
  }

  return {
    over: (name, query) => (arg) => {
      const key = openingKey(name, arg);
      if (!(name in firstAsked)) {
        firstAsked[name] = isNewDocument(opening?.servedAt) ? key : undefined;
      }
      const answer = firstAsked[name] === key ? sent[key] : undefined;
      return answer?.into(query(arg)) ?? query(arg);
    },
    take: async <T>(name: string, arg?: object) => {
      const key = openingKey(name, arg);
      const answer = answers[key];
      answers[key] = undefined;
      // eslint-disable-next-line @typescript-eslint/consistent-type-assertions -- the server asked the same query
      return answer ? ((await arrivesWithDocument(answer)) as T | null) : null;
    },
  };
}
