import { MigrationJobState } from "#lib/api/index.js";
import type {
  ConnectorStatusInfo,
  DataSourceInfo,
  MigrationJobInfo,
  MigrationJobStatus,
} from "#lib/api/index.js";
import { completedImportResult } from "#lib/migration/migration-failure-copy.svelte.js";

const LIVE_STATES: (MigrationJobState | undefined)[] = [
  MigrationJobState.Running,
  MigrationJobState.Pending,
];

/**
 * The import that setup goes on with, out of the site's `history`: one still running, or one that
 * finished.
 *
 * Whoever started it, in whichever browser, it is the import of this setup: a site keeps its runs
 * for ever, but it also never opens setup again once setup is recorded as complete.
 */
export function findSetupImport(history: readonly MigrationJobInfo[] | undefined) {
  return (
    history?.find((run) => LIVE_STATES.includes(run.state)) ??
    history?.find((run) => run.state === MigrationJobState.Completed)
  );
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
  /** How a finished import ended. */
  outcome?: Pick<MigrationJobStatus, "state" | "hasFailures" | "collectionProgress">;
}

/** The first thing still to do, by what the site has, or null for the first question. */
export function resumePoint(site: SiteFacts): SetupResume | null {
  const saved = site.connectors?.filter((c) => c.hasDatabaseConfig && c.isEnabled) ?? [];
  const nightscout = saved.find((c) => c.connectorName === "nightscout");

  const run = findSetupImport(site.history);
  if (run?.id) {
    if (run.state !== MigrationJobState.Completed)
      return { step: "import", jobId: run.id, live: true, nightscout: !!nightscout };
    return {
      step: "finish",
      path: "migration",
      importResult: site.outcome ? completedImportResult(site.outcome) : "complete",
      nightscout: !!nightscout,
    };
  }

  if (nightscout) {
    const stopped = site.history?.[0]?.id;
    return stopped
      ? { step: "import", jobId: stopped, live: false, nightscout: true }
      : {
          step: "units",
          startsImport: site.history !== undefined,
          secret: nightscout.hasSecrets === true,
        };
  }

  // A connector saves its settings before its sign-in, so without the sign-in it is not connected.
  if (saved.some((c) => c.hasSecrets))
    return { step: "finish", path: "fresh", source: "connector-saved" };

  // An app can send before anyone answered a question, and then the questions come first.
  const appSends = site.dataSources?.some((s) => !s.connectorId && (s.entriesLast24h ?? 0) > 0);
  return appSends && site.timezone
    ? { step: "finish", path: "fresh", source: "uploader-receiving" }
    : null;
}
