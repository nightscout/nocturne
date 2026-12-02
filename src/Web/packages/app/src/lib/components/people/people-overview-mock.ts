import type * as Reads from "#lib/api/generated/myTenants.generated.remote.js";

/**
 * A stand-in for the People reads of `myTenants.generated.remote.js`, so a test
 * file serves the page its own data without a request. A test file mocks the
 * module with this one and sets the handler of each read it uses:
 *
 * `vi.mock("#lib/api/generated/myTenants.generated.remote.js", () =>
 * import("./people-overview-mock.js"));`
 *
 * A read the test sets no handler for answers as for a page that never asks for
 * it: the groups are empty, the reads of one person are still loading, and the
 * others throw.
 */

type Handler<Read extends (...args: never[]) => unknown> = {
  bivariant(...args: Parameters<Read>): unknown;
}["bivariant"];

type Read<Value> = {
  current: () => Value | undefined;
  error?: () => unknown;
  loading?: () => boolean;
  refresh?: () => unknown;
};

/**
 * A remote query as the page reads it. Each field is read live, so a test
 * changes what the page sees by changing its own state.
 */
export function remoteQuery<Value>(read: Read<Value>) {
  return {
    get current() {
      return read.current();
    },
    get error() {
      return read.error?.();
    },
    get loading() {
      return read.loading?.() ?? false;
    },
    refresh: () => Promise.resolve(read.refresh?.()),
  };
}

/** A read that has not answered yet. */
export const pendingQuery = () =>
  remoteQuery({ current: () => undefined, loading: () => true });

export const handlers: {
  overview: Handler<typeof Reads.getOverview>;
  review: Handler<typeof Reads.getReview>;
  groups: Handler<typeof Reads.getGroups>;
  person: Handler<typeof Reads.getPerson>;
  personReview: Handler<typeof Reads.getPersonReview>;
} = {
  overview: () => {
    throw new Error("The test set no overview read");
  },
  review: () => {
    throw new Error("The test set no review read");
  },
  groups: () => remoteQuery({ current: () => [] }),
  person: () => {
    throw new Error("The test set no person read");
  },
  personReview: pendingQuery,
};

export const getOverview = (...args: Parameters<typeof Reads.getOverview>) =>
  handlers.overview(...args);
export const getReview = (...args: Parameters<typeof Reads.getReview>) =>
  handlers.review(...args);
export const getGroups = (...args: Parameters<typeof Reads.getGroups>) =>
  handlers.groups(...args);
export const getPerson = (...args: Parameters<typeof Reads.getPerson>) =>
  handlers.person(...args);
export const getPersonReview = (
  ...args: Parameters<typeof Reads.getPersonReview>
) => handlers.personReview(...args);
