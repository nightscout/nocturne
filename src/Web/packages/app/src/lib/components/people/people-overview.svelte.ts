import { untrack } from "svelte";
import { getOverview } from "#lib/api/generated/myTenants.generated.remote.js";
import type { OverviewRuleSet } from "@nocturne/api-client";
import { readServerClock, serverClockKnown } from "#lib/stores/server-clock.svelte.js";
import { refreshOnVisible } from "#lib/utils/refresh-on-return.svelte.js";
import { followOverview } from "./live-overview.svelte.js";
import { goalsPending } from "./person-goals.svelte.js";
import { PERSON_POLL_MS } from "./person.js";
import { overviewRequest, type QueryState } from "./people-query.js";
import type { PeopleTab } from "./people-tab.js";
import { RULES_PENDING_REREAD_MS } from "./rules-pending.js";

export { RULES_PENDING_REREAD_MS };

/**
 * Whether the API still checks a rule or a filter for some people of an answer, so a page reads
 * again soon.
 */
export function awaitsChecks(
  answer: { peopleWithRulesPending?: number; peopleLeftOutPending?: number } | undefined
): boolean {
  return (answer?.peopleWithRulesPending ?? 0) > 0 || (answer?.peopleLeftOutPending ?? 0) > 0;
}

/**
 * A tab and the query it reads; null while the tab's own query is not known yet, as for a view not
 * yet read.
 */
export type PeopleRead = { tab: PeopleTab; query: QueryState } | null;

/**
 * The overview read of a tab with its query, kept current by the one-minute poll and the
 * `/overview` feed. The read follows `read` as it changes, and there is none while it is null.
 * `alongside` is read again on each poll with it. `rules` names the flag rules the API judges
 * beside the fixed reasons: the page reads every rule that applies to the viewer, and the wall,
 * which others in the room see too, reads its teams' rules and not the viewer's own. While `goals`
 * answers true, each person carries their goals. While the API says rules, filters or a person's
 * goals are still being checked for some people, the read runs again after
 * {@link RULES_PENDING_REREAD_MS}. `answeredWithGoals` is whether the last answer was read with
 * goals. Each answer gives the server's clock, which a host without a site has from nothing else.
 * Call during component initialization.
 */
export function followPeople(
  read: () => PeopleRead,
  alongside: () => void,
  rules: OverviewRuleSet,
  goals: () => boolean = () => false
) {
  let firstAsked: number | undefined;
  // Whether a read is open whose own time of asking dates its answer.
  let dating = false;
  const query = $derived.by(() => {
    const current = read();
    if (!current) return null;
    const asked = Date.now();
    const next = getOverview(overviewRequest(current.tab, current.query, rules, goals()));
    // An answer already here was asked for at a time nobody noted, and a query already open can be
    // one this page asked for before.
    firstAsked = untrack(() => next.ready) ? undefined : (firstAsked ?? asked);
    return next;
  });
  async function readAgain() {
    const asked = Date.now();
    const current = query;
    const held = current?.current?.serverMills;
    try {
      await current?.refresh();
    } catch {
      // The page shows the query's error.
      return;
    }
    const servedAt = current?.current?.serverMills;
    // A later refresh that fails ends this one with the answer from before both.
    if (servedAt && servedAt !== held) readServerClock(servedAt, asked);
  }
  $effect(() => {
    if (query?.error) firstAsked = undefined;
  });
  $effect(() => {
    const servedAt = query?.current?.serverMills;
    if (!servedAt || serverClockKnown() || dating) return;
    untrack(() => {
      if (readServerClock(servedAt, firstAsked)) return;
      dating = true;
      void readAgain().finally(() => (dating = false));
    });
  });
  $effect(() => {
    const current = query?.current;
    if (!awaitsChecks(current) && !(current?.tenants ?? []).some(goalsPending)) return;
    const reread = setTimeout(() => void readAgain(), RULES_PENDING_REREAD_MS);
    return () => clearTimeout(reread);
  });
  let answeredWithGoals = $state(false);
  $effect.pre(() => {
    if (query?.current) answeredWithGoals = goals();
  });
  // A bare await would answer with the value this page already holds.
  refreshOnVisible(() => {
    void readAgain();
    alongside();
  }, PERSON_POLL_MS);
  const feed = followOverview(() => void readAgain());
  return {
    get query() {
      return query;
    },
    get answeredWithGoals() {
      return answeredWithGoals;
    },
    get live() {
      return feed.live;
    },
  };
}
