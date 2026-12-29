import { MigrationJobState } from "#lib/api/index.js";
import { findSetupImport, resumePoint, type SetupResume } from "./setup-resume";

const READ_TIMEOUT_MS = 5000;

/**
 * Reads from the site where its open setup goes on. When a read fails, setup opens at an earlier
 * step. The import looks for a run again before it starts one.
 */
export async function setupResumeFor(
  api: Pick<App.Locals["apiClient"], "migration" | "configuration" | "services" | "tenantSettings">
): Promise<SetupResume | null> {
  const read = <T>(request: (signal: AbortSignal) => Promise<T>) =>
    request(AbortSignal.timeout(READ_TIMEOUT_MS)).catch(() => undefined);

  const [history, connectors, dataSources, units] = await Promise.all([
    read((signal) => api.migration.getHistory(signal)),
    read((signal) => api.configuration.getAllConnectorStatus(signal)),
    read((signal) => api.services.getActiveDataSources(signal)),
    read((signal) => api.tenantSettings.getUnitsAndTimezone(undefined, false, signal)),
  ]);

  const run = findSetupImport(history);
  const outcome =
    run?.id && run.state === MigrationJobState.Completed
      ? await read((signal) => api.migration.getStatus(run.id!, signal))
      : undefined;

  return resumePoint({
    history,
    connectors,
    dataSources,
    timezone: units?.timezone,
    outcome,
  });
}
