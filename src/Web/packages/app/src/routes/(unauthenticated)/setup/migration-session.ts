import * as migrationRemote from "#lib/api/generated/migrations.generated.remote.js";
import { fresh } from "#lib/api/fresh-query.js";
import { findSetupImport, findUsefulImport, setupRuns } from "./setup-resume";

/** The import this setup shows, or undefined. It never starts one. */
export async function resumeMigration(): Promise<string | undefined> {
  return findSetupImport(await fresh(migrationRemote.getHistory()))?.id;
}

/** The import to show: the useful one, or else the last one, which stopped or copied nothing. */
export async function lastMigration(): Promise<{ id: string; stopped: boolean } | undefined> {
  const history = await fresh(migrationRemote.getHistory());
  const current = findUsefulImport(history)?.id;
  if (current) return { id: current, stopped: false };
  const last = setupRuns(history)?.[0]?.id;
  return last ? { id: last, stopped: true } : undefined;
}

const usefulMigration = async () =>
  findUsefulImport(await fresh(migrationRemote.getHistory()))?.id;

/**
 * The import this setup goes on with, started from the saved connector when there is none, or when
 * the last one copied nothing: the API secret can be another one since. The
 * server runs one import at a time, so when another browser starts it in the same moment, this one
 * follows that import.
 */
export async function startOrResumeMigration(connectorName: string): Promise<string | undefined> {
  const existing = await usefulMigration();
  if (existing) return existing;

  try {
    return (await migrationRemote.startFromConnector(connectorName))?.id;
  } catch (refusal) {
    const started = await usefulMigration().catch(() => undefined);
    if (started) return started;
    throw refusal;
  }
}
