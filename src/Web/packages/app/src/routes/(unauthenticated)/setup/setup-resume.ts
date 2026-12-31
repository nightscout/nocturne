import { MigrationJobState } from "#lib/api/index.js";
import type { ConnectorStatusInfo, DataSourceInfo, MigrationJobInfo } from "#lib/api/index.js";
import { completedImportResult } from "#lib/migration/migration-failure-copy.svelte.js";

const LIVE_STATES: (MigrationJobState | undefined)[] = [
  MigrationJobState.Running,
  MigrationJobState.Pending,
];

/**
 * The runs of `history` that can be of this setup. One that read a Nightscout site other than the
 * saved one is of a setup that the person took back.
 */
export function setupRuns(history: readonly MigrationJobInfo[] | undefined) {
  return history?.filter((run) => run.isFromSavedNightscout !== false);
}

const isCompleted = (run: MigrationJobInfo) => run.state === MigrationJobState.Completed;

/**
 * The import that makes a second one needless, out of the site's `history`: one still running, or
 * one that finished and copied something.
 *
 * Whoever started it, in whichever browser, it is the import of this setup: a site keeps its runs
 * for ever, but it also never opens setup again once setup is recorded as complete.
 */
export function findUsefulImport(history: readonly MigrationJobInfo[] | undefined) {
  const runs = setupRuns(history);
  return (
    runs?.find((run) => LIVE_STATES.includes(run.state)) ??
    runs?.find((run) => isCompleted(run) && completedImportResult(run) !== "nothing")
  );
}

/**
 * The import that setup shows: the useful one, or the newest one when that finished and copied
 * nothing.
 */
export function findSetupImport(history: readonly MigrationJobInfo[] | undefined) {
  const useful = findUsefulImport(history);
  if (useful) return useful;
  const newest = setupRuns(history)?.[0];
  return newest && isCompleted(newest) ? newest : undefined;
}

/** Where setup opens for a browser that kept no place of its own. */
export type SetupResume =
  | { step: "import"; jobId: string; live: boolean; nightscout: boolean }
  | {
      step: "units";
      /** The site has no import yet, so one starts after this step. False when that is not known. */
      startsImport: boolean;
      /** The API secret is saved too. A site that needs one can otherwise be only half connected. */
      secret: boolean;
    }
  | {
      step: "finish";
      path: "migration";
      importResult: "complete" | "partial" | "nothing";
      nightscout: boolean;
    }
  | { step: "finish"; path: "fresh"; source: "connector-saved" | "uploader-receiving" };

/** What the site says of itself. A part that could not be read is undefined. */
export interface SiteFacts {
  history?: MigrationJobInfo[];
  connectors?: ConnectorStatusInfo[];
  dataSources?: DataSourceInfo[];
  /** The time zone the units step saved. A step before it was answered or skipped by then. */
  timezone?: string;
}

const savedConnectors = (site: SiteFacts) =>
  site.connectors?.filter((c) => c.hasDatabaseConfig && c.isEnabled) ?? [];

const appSends = (site: SiteFacts) =>
  site.dataSources?.some((s) => !s.connectorId && (s.entriesLast24h ?? 0) > 0) ?? false;

/**
 * How the site already gets data, whichever browser connected it. Null when it gets none, and
 * undefined when that is not known.
 */
export function connectedSource(
  site: SiteFacts
): "connector-saved" | "uploader-receiving" | null | undefined {
  const connectors = savedConnectors(site);
  // A connector saves its settings before its sign-in, so without the sign-in it is not connected.
  if (connectors.some((c) => c.hasSecrets)) return "connector-saved";
  if (appSends(site)) return "uploader-receiving";
  // Only some Nightscout sites need the API secret.
  const unclear = connectors.some((c) => c.connectorName === "nightscout");
  return unclear || !site.connectors || !site.dataSources ? undefined : null;
}

/** The first thing still to do, by what the site has, or null for the first question. */
export function resumePoint(site: SiteFacts): SetupResume | null {
  const nightscout = savedConnectors(site).find((c) => c.connectorName === "nightscout");

  const run = findSetupImport(site.history);
  if (run?.id) {
    if (run.state !== MigrationJobState.Completed)
      return { step: "import", jobId: run.id, live: true, nightscout: !!nightscout };
    return {
      step: "finish",
      path: "migration",
      importResult: completedImportResult(run),
      nightscout: !!nightscout,
    };
  }

  if (nightscout) {
    const stopped = setupRuns(site.history)?.[0]?.id;
    return stopped
      ? { step: "import", jobId: stopped, live: false, nightscout: true }
      : {
          step: "units",
          startsImport: site.history !== undefined,
          secret: nightscout.hasSecrets === true,
        };
  }

  const source = connectedSource(site);
  // An app can send before anyone answered a question, and then the questions come first.
  if (!source || (source === "uploader-receiving" && !site.timezone)) return null;
  return { step: "finish", path: "fresh", source };
}
