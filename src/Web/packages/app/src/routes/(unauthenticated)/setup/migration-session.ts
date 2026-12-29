import * as migrationRemote from "#lib/api/generated/migrations.generated.remote.js";
import { fresh } from "#lib/api/fresh-query.js";
import { findSetupImport } from "./setup-resume";

/** The import this setup goes on with, or undefined. It never starts one. */
export async function resumeMigration(): Promise<string | undefined> {
  return findSetupImport(await fresh(migrationRemote.getHistory()))?.id;
}

/**
 * The import this setup goes on with, started from the saved connector when there is none. The
 * server runs one import at a time, so when another browser starts it in the same moment, this one
 * follows that import.
 */
export async function startOrResumeMigration(connectorName: string): Promise<string | undefined> {
  const existing = await resumeMigration();
  if (existing) return existing;

  try {
    return (await migrationRemote.startFromConnector(connectorName))?.id;
  } catch (refusal) {
    const started = await resumeMigration().catch(() => undefined);
    if (started) return started;
    throw refusal;
  }
}
