import { MigrationJobState } from "#lib/api/index.js";
import type {
  AvailableConnector,
  DataSourceInfo,
  MigrationJobInfo,
  MigrationJobStatus,
} from "#lib/api/index.js";
import { migrationRunNoteIsFault } from "#lib/migration/migration-failure-copy.svelte.js";
import { connectedSources } from "#lib/setup-plan/plan-marks.js";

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
  /** Nightscout is connected, and its import starts after this step. */
  | { step: "units" }
  | { step: "finish"; path: "migration"; importResult: "complete" | "partial"; nightscout: boolean }
  | { step: "finish"; path: "fresh"; source: "connector-saved" | "uploader-receiving" };

export interface SiteFacts {
  history?: MigrationJobInfo[];
  connectors?: AvailableConnector[];
  dataSources?: DataSourceInfo[];
  /** The time zone the units step saved. A step before it was answered or skipped by then. */
  timezone?: string;
  /** How a finished import ended. */
  outcome?: Pick<MigrationJobStatus, "state" | "hasFailures">;
}

/** The first thing still to do, by what the site has, or null for the first question. */
export function resumePoint(site: SiteFacts): SetupResume | null {
  const connected = connectedSources(site.connectors ?? [], site.dataSources ?? []);
  const nightscout = connected.has("nightscout");

  const run = findSetupImport(site.history);
  if (run?.id) {
    if (run.state !== MigrationJobState.Completed)
      return { step: "import", jobId: run.id, live: true, nightscout };
    const partial = site.outcome !== undefined && migrationRunNoteIsFault(site.outcome);
    return {
      step: "finish",
      path: "migration",
      importResult: partial ? "partial" : "complete",
      nightscout,
    };
  }

  if (nightscout) {
    const stopped = site.history?.[0]?.id;
    return stopped
      ? { step: "import", jobId: stopped, live: false, nightscout }
      : { step: "units" };
  }

  // Data can also come in before anyone answered a question, and then the questions come first.
  if (connected.size === 0 || !site.timezone) return null;
  return {
    step: "finish",
    path: "fresh",
    source: site.connectors?.some((connector) => connector.isConfigured)
      ? "connector-saved"
      : "uploader-receiving",
  };
}
