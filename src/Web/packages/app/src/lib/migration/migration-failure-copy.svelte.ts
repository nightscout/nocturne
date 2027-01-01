import {
  MigrationConnectionFailure,
  MigrationFailureCause,
  MigrationJobState,
  MigrationSkipCause,
} from "#lib/api/index.js";
import type { ProblemCodeMessages } from "#lib/forms/submit-error.js";
import { privateAddressMessages } from "#lib/connectors/private-address.svelte.js";
import { ownMessage } from "#lib/utils/own-message.js";

const connectionMessages: Record<MigrationConnectionFailure, string> = {
  [MigrationConnectionFailure.Failed]:
    "The connection test failed. Check the details and try again.",
  [MigrationConnectionFailure.NightscoutUrlMissing]: "Enter the Nightscout URL.",
  [MigrationConnectionFailure.NightscoutUrlInvalid]:
    "The Nightscout URL must start with http:// or https://.",
  [MigrationConnectionFailure.MongoConnectionStringMissing]: "Enter the MongoDB connection string.",
  [MigrationConnectionFailure.MongoDatabaseNameMissing]: "Enter the MongoDB database name.",
  [MigrationConnectionFailure.MongoDatabaseNameInvalid]:
    "The MongoDB database name has a character that MongoDB does not allow. Check the name.",
  [MigrationConnectionFailure.MongoConnectionStringInvalid]:
    "Nocturne could not read the MongoDB connection string. Check it and try again.",
  [MigrationConnectionFailure.MongoSignInUnsupported]:
    "Nocturne does not support the sign-in method in this MongoDB connection string. Use a user name and password.",
  [MigrationConnectionFailure.ApiSecretRejected]:
    "Nightscout did not accept the API secret. Check the secret and try again.",
  [MigrationConnectionFailure.ApiSecretMissing]: "Enter the API secret.",
  [MigrationConnectionFailure.Refused]:
    "Nightscout refused the request. A firewall, a proxy or the API secret can cause this.",
  [MigrationConnectionFailure.Unreachable]:
    "Nocturne could not reach Nightscout. Check the URL and that the site is online.",
  [MigrationConnectionFailure.NotSent]:
    "Nocturne did not send the request because the address is not allowed. Check the URL.",
  [MigrationConnectionFailure.PrivateAddressNotAllowed]:
    "This address is on the private network of the server, and the server has more than one site. Ask a platform administrator to start the import.",
  [MigrationConnectionFailure.SourceError]:
    "Nightscout answered with an error. Check that the URL is a Nightscout site.",
};

const failureMessages: Record<MigrationFailureCause, string> = {
  [MigrationFailureCause.ApiSecretRejected]:
    "Nightscout refused access to this data. Check the API secret and start the import again.",
  [MigrationFailureCause.Unreachable]:
    "Nocturne could not reach Nightscout. Check the address, or start the import again later.",
  [MigrationFailureCause.NotSent]:
    "Nocturne did not send the request because the address is not allowed. Check the URL.",
  [MigrationFailureCause.PrivateAddressNotAllowed]:
    "This address is on the private network of the server, and the server has more than one site. Ask a platform administrator to start the import.",
  [MigrationFailureCause.Status]:
    "Nightscout answered with an error for this data. Start the import again later.",
  [MigrationFailureCause.Internal]: "Nocturne could not save this data. Start the import again.",
  [MigrationFailureCause.PartialAccess]:
    "Nightscout did not allow this API secret to read this data.",
  [MigrationFailureCause.StarterRemoved]:
    "The person who started this import no longer has access. Start the import again.",
  [MigrationFailureCause.Unknown]: "This data was not imported. Start the import again.",
};

const skipMessages: Record<MigrationSkipCause, string> = {
  [MigrationSkipCause.Unknown]: "This data was skipped.",
  [MigrationSkipCause.NeedsAdminSecret]:
    "Skipped. To import access tokens, use an admin API secret.",
  [MigrationSkipCause.NoProfileEndpoint]: "Skipped. This Nightscout has no profile to import.",
  [MigrationSkipCause.NotInMongoMode]: "Skipped. This data cannot be imported from MongoDB.",
};

/** The sentence for a failed connection test, or the generic line for none or an unknown reason. */
export function connectionFailureText(
  reason: MigrationConnectionFailure | string | null | undefined
) {
  return (
    ownMessage(connectionMessages, reason) ?? connectionMessages[MigrationConnectionFailure.Failed]
  );
}

/** The sentence for a collection that failed, or the generic line for none or an unknown cause. */
export function collectionFailureText(cause: MigrationFailureCause | string | null | undefined) {
  return ownMessage(failureMessages, cause) ?? failureMessages[MigrationFailureCause.Unknown];
}

/** The sentence for a collection that was skipped, or the generic line for none or an unknown cause. */
export function collectionSkipText(cause: MigrationSkipCause | string | null | undefined) {
  return ownMessage(skipMessages, cause) ?? skipMessages[MigrationSkipCause.Unknown];
}

/** The sentence for each problem code a refused start of a migration carries. */
export function migrationProblemMessages(): ProblemCodeMessages {
  return {
    ...privateAddressMessages(),
    migration_url_invalid: connectionMessages[MigrationConnectionFailure.NightscoutUrlInvalid],
    migration_url_missing: connectionMessages[MigrationConnectionFailure.NightscoutUrlMissing],
    migration_mongo_connection_missing:
      connectionMessages[MigrationConnectionFailure.MongoConnectionStringMissing],
    migration_mongo_database_missing:
      connectionMessages[MigrationConnectionFailure.MongoDatabaseNameMissing],
    migration_mongo_database_invalid:
      connectionMessages[MigrationConnectionFailure.MongoDatabaseNameInvalid],
    migration_mongo_connection_invalid:
      connectionMessages[MigrationConnectionFailure.MongoConnectionStringInvalid],
    migration_mongo_sign_in_unsupported:
      connectionMessages[MigrationConnectionFailure.MongoSignInUnsupported],
    migration_connector_not_saved: "Your Nightscout connection is not saved yet.",
    migration_connector_no_url:
      "Your Nightscout connection has no URL. Enter it in the connection settings.",
    migration_already_running: "An import is already running. Wait for it to finish.",
  };
}

type RunOutcome = {
  state?: MigrationJobState;
  /** Why the run ended. It can end before it reaches a collection. */
  failureCause?: MigrationFailureCause | undefined;
  hasFailures?: boolean;
  hasUnimportedCollections?: boolean;
  /** Only the history of runs gives it; the status of one run gives it by collection. */
  documentsMigrated?: number;
  collectionProgress?: Record<
    string,
    { failureCause?: MigrationFailureCause | undefined; documentsMigrated?: number }
  >;
};

/**
 * The note under a run that ended, or null when its badge says all there is to say. A failed run
 * gets its own cause, unless a collection beside the note already says why it failed.
 */
export function migrationRunNote(run: RunOutcome): string | null {
  switch (run.state) {
    case MigrationJobState.Failed:
      if (
        Object.values(run.collectionProgress ?? {}).some(
          (c) => c.failureCause === MigrationFailureCause.StarterRemoved
        )
      )
        return failureMessages[MigrationFailureCause.StarterRemoved];
      if (
        run.failureCause &&
        !Object.values(run.collectionProgress ?? {}).some((c) => c.failureCause)
      )
        return stoppedImportText(run, { retryHere: false });
      return "The import failed. Check the source details, then start it again.";
    case MigrationJobState.Interrupted:
      return "The import stopped because the server restarted. Start it again.";
    case MigrationJobState.Completed:
      if (!run.hasUnimportedCollections) return null;
      return run.hasFailures
        ? "Some collections were not imported. Start the import again to retry them."
        : "Some collections were skipped.";
    default:
      return null;
  }
}

/** Whether the note from {@link migrationRunNote} reports a fault rather than a skip. */
export function migrationRunNoteIsFault(run: RunOutcome): boolean {
  return (
    run.state === MigrationJobState.Failed ||
    run.state === MigrationJobState.Interrupted ||
    (run.hasFailures ?? false)
  );
}

/** The causes that a change of the address or the API secret can end. */
const SOURCE_CAUSES: readonly MigrationFailureCause[] = [
  MigrationFailureCause.ApiSecretRejected,
  MigrationFailureCause.NotSent,
  MigrationFailureCause.PrivateAddressNotAllowed,
  MigrationFailureCause.Unreachable,
  MigrationFailureCause.Status,
];

/** What ends a whole run comes first, since a collection can have failed for less before it. */
const CAUSES_BY_WEIGHT: readonly MigrationFailureCause[] = [
  MigrationFailureCause.StarterRemoved,
  ...SOURCE_CAUSES,
  MigrationFailureCause.PartialAccess,
  MigrationFailureCause.Internal,
];

function stoppedImportCause(run: RunOutcome): MigrationFailureCause | undefined {
  if (run.failureCause && run.failureCause !== MigrationFailureCause.Unknown)
    return run.failureCause;
  const stored = Object.values(run.collectionProgress ?? {}).map((c) => c.failureCause);
  return CAUSES_BY_WEIGHT.find((cause) => stored.includes(cause));
}

/** How many documents a run brought in, over all its collections. */
export function documentsImported(run: RunOutcome): number {
  return (
    run.documentsMigrated ??
    Object.values(run.collectionProgress ?? {}).reduce(
      (sum, c) => sum + (c.documentsMigrated ?? 0),
      0
    )
  );
}

/** How an import that completed ended. */
export function completedImportResult(run: RunOutcome): "complete" | "partial" | "nothing" {
  if (!migrationRunNoteIsFault(run)) return "complete";
  const counted = run.documentsMigrated !== undefined || run.collectionProgress !== undefined;
  return counted && documentsImported(run) === 0 ? "nothing" : "partial";
}

/** The address can be of a site that is not Nightscout: it answers, and nothing in it can be used. */
function noUsableAnswer(run: RunOutcome): boolean {
  return stoppedImportCause(run) === MigrationFailureCause.Internal && documentsImported(run) === 0;
}

/**
 * Why an import stopped, for the page that shows only that import. `retryHere` says that the page
 * has a "Try again" button.
 */
export function stoppedImportText(run: RunOutcome, { retryHere }: { retryHere: boolean }): string {
  if (run.state === MigrationJobState.Cancelled) return "The import was canceled.";
  if (run.state === MigrationJobState.Interrupted)
    return retryHere
      ? "The import stopped because the server restarted. Select Try again."
      : "The import stopped because the server restarted. Start it again.";
  if (noUsableAnswer(run))
    return "Nocturne could not use the answer from Nightscout. Check the address and start the import again.";
  return (
    ownMessage(failureMessages, stoppedImportCause(run)) ??
    (retryHere
      ? "The import stopped before it finished. Select Try again."
      : "The import stopped before it finished. Start it again.")
  );
}

/** Whether another address or API secret can end what stopped the import. */
export function stoppedAtSource(run: RunOutcome): boolean {
  if (run.state !== MigrationJobState.Failed) return false;
  const cause = stoppedImportCause(run);
  return noUsableAnswer(run) || (cause !== undefined && SOURCE_CAUSES.includes(cause));
}
