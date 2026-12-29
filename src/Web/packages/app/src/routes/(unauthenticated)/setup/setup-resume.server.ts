import { MigrationJobState } from "#lib/api/index.js";
import { findSetupImport, resumePoint, type SetupResume } from "./setup-resume";

/** Bounds each read, so a slow list costs the resumed place and not the page. */
const READ_TIMEOUT_MS = 5000;

/**
 * Reads from the site where its open setup goes on. What cannot be read counts as not there, so
 * setup then opens at an earlier step. The import looks for a run again before it starts one.
 */
export async function setupResumeFor(
  api: Pick<App.Locals["apiClient"], "migration" | "services" | "tenantSettings">
): Promise<SetupResume | null> {
  const read = <T>(request: (signal: AbortSignal) => Promise<T>) =>
    request(AbortSignal.timeout(READ_TIMEOUT_MS)).catch(() => undefined);

  const [history, overview, units] = await Promise.all([
    read((signal) => api.migration.getHistory(signal)),
    read((signal) => api.services.getServicesOverview(signal)),
    read((signal) => api.tenantSettings.getUnitsAndTimezone(undefined, false, signal)),
  ]);

  const run = findSetupImport(history);
  const outcome =
    run?.id && run.state === MigrationJobState.Completed
      ? await read((signal) => api.migration.getStatus(run.id!, signal))
      : undefined;

  return resumePoint({
    history,
    connectors: overview?.availableConnectors,
    dataSources: overview?.activeDataSources,
    timezone: units?.timezone,
    outcome,
  });
}
