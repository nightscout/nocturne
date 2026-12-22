import {
  AppBuildJobState,
  AppBuildLinkState,
  AppBuildRepositoryProblem,
  AppBuildRunState,
} from "#lib/api/index.js";
import {
  describeRemoteError,
  errorCode,
  errorMessage,
  errorStatus,
  type RemoteErrorPolicy,
} from "#lib/forms/submit-error.js";
import { recordApiFailure } from "#lib/support/api-failure-log.js";
import type { ImportProblem, NewPasswordProblem } from "#lib/app-builds/keystore.js";
import { isInProgress } from "./run-progress.js";

// Every string here is behind a function: wuchale turns a translated string in a `.svelte.ts`
// module into derived state, which a module cannot export.

/**
 * The sentence for each `AppBuildException` code, or undefined for a code this page does not know.
 * The GitHub callback's `?error=` and a refused command both carry these codes.
 */
export function errorText(code: string | null | undefined): string | undefined {
  switch (code) {
    case "not_configured":
      return "App builds are not configured on this Nocturne server.";
    case "unknown_target":
      return "Nocturne does not know this app.";
    case "not_linked":
      return "No repository is connected. Connect a repository first.";
    case "repository_not_chosen":
      return "Select a repository first.";
    case "repository_not_in_installation":
      return "You cannot use this repository. Select a repository that you are an admin of and that the Nocturne GitHub app can get access to.";
    case "repository_invalid":
      return "The repository did not pass the checks. It must be private and made from the template of the app.";
    case "repository_not_found":
      return "GitHub could not find the repository. Connect the repository again.";
    case "run_not_found":
      return "Nocturne could not find this build on GitHub. Reload the page.";
    case "secret_not_allowed":
      return "Nocturne cannot write this secret to the repository.";
    case "input_invalid":
      return "Nocturne did not accept a value. Check the values and try again.";
    case "invalid_state":
      return "The connection attempt is not valid or it expired. Start again from this page.";
    case "installation_not_yours":
      return "Your GitHub account cannot get access to this installation. Connect again with the GitHub account that has the repository.";
    case "no_admin_repository":
      return "You are not an admin of a repository that the Nocturne GitHub app can get access to. Give the app access to your build repository, then connect again.";
    case "not_linker":
      return "Only the person who connected this repository can do this.";
    case "linker_not_admin":
      return "The person who connected this repository is not an admin of it now. Connect the repository again with an admin account.";
    case "signed_out":
      return "You were not signed in to Nocturne when GitHub sent you back. Sign in, then connect again.";
    case "forbidden":
      return "Your Nocturne account cannot use app builds now. Sign in again. If the problem continues, ask a site owner.";
    case "installation_gone":
      return "The Nocturne GitHub app is not installed on the repository now. Connect the repository again.";
    case "authorization_denied":
      return "GitHub did not give access. Connect again, and approve the request on GitHub.";
    case "github_refused":
      return "GitHub refused the request. Try again. If the problem continues, connect the repository again.";
    case "github_rejected":
      return "GitHub did not accept the request. Check the values and try again.";
    case "github_rate_limited":
      return "GitHub received too many requests. Wait some minutes, then try again.";
    case "github_unavailable":
      return "GitHub did not respond. Try again later.";
    default:
      return undefined;
  }
}

/** The banner for the GitHub callback's `?error=` code. */
export function callbackErrorText(code: string): string {
  return errorText(code) ?? "Nocturne could not connect the repository. Try again.";
}

/**
 * The codes that say the page is out of date: it showed a control for a connection, an app or a
 * feature that the server does not have now. Their own sentences tell the person to connect a
 * repository, which this page does not offer while it shows one connected.
 */
const STALE_PAGE_CODES: readonly string[] = ["not_linked", "unknown_target", "not_configured"];

/**
 * The API sends each code twice: as the problem's `code`, which the generated wrappers forward on
 * every 4xx, and as its detail, which they forward as the message on 400, 403, 409 and 5xx. A 429
 * can come from Nocturne's own limiter as well as from GitHub, so the house wording answers it.
 */
const POLICY: RemoteErrorPolicy = {
  missing: stalePageText,
  forbiddenReason: true,
  serverError: false,
  fault: () => "Nocturne could not complete the request. Try again.",
};

/** A 404 from this page's own control: reloading shows what the server has now. */
function stalePageText(): string {
  return "The app build connection changed. Reload the page.";
}

/** The sentence for a rejected remote call. Each one is recorded for the support form. */
export function describeError(err: unknown): string {
  const status = errorStatus(err);
  const code = errorCode(err);
  const known =
    status === 429 || (code !== undefined && STALE_PAGE_CODES.includes(code))
      ? undefined
      : (errorText(code) ??
        errorText(errorMessage(err)) ??
        (status === 403 ? errorText("forbidden") : undefined));
  if (known === undefined) {
    // Only the status goes on: this API's bodies are codes, so an unknown one is not a sentence.
    return describeRemoteError(
      { status },
      "Nocturne could not complete the request. Try again.",
      POLICY
    );
  }
  recordApiFailure(status, known);
  return known;
}

/**
 * The sentence for a rejected read of one build. A 404 with no code this page knows does not say
 * what is missing: the build, the connection, or the route on an older server. One with a code is
 * answered as {@link describeError} answers it.
 */
export function describeRunError(err: unknown): string {
  if (errorStatus(err) !== 404 || errorText(errorCode(err)) !== undefined)
    return describeError(err);
  const text = "Nocturne could not get the details of this build. Reload the page.";
  recordApiFailure(404, text);
  return text;
}

export function linkedText(): string {
  return "The repository is connected to Nocturne.";
}

export function targetTitle(targetId: string | undefined): string {
  switch (targetId) {
    case "aaps":
      return "AAPS";
    default:
      return targetId ?? "";
  }
}

export function targetDescription(targetId: string | undefined): string | undefined {
  switch (targetId) {
    case "aaps":
      return "AndroidAPS, built by the AAPS Builder workflow in your GitHub repository.";
    default:
      return undefined;
  }
}

/** The name of the GitHub template the target's repository is made from, when it is known. */
export function templateName(targetId: string | undefined): string | undefined {
  switch (targetId) {
    case "aaps":
      return "AAPS Builder";
    default:
      return undefined;
  }
}

export function linkStateLabel(state: AppBuildLinkState | undefined): string {
  switch (state) {
    case AppBuildLinkState.RepositoryNotChosen:
      return "Select a repository";
    case AppBuildLinkState.Unreachable:
      return "GitHub not available";
    case AppBuildLinkState.Invalid:
      return "Repository not correct";
    case AppBuildLinkState.LinkerNotAdmin:
      return "Admin role missing";
    case AppBuildLinkState.SecretsMissing:
      return "Signing key missing";
    case AppBuildLinkState.Ready:
      return "Ready";
    default:
      return "Unknown";
  }
}

export function problemText(
  problem: AppBuildRepositoryProblem,
  targetId: string | undefined
): string {
  switch (problem) {
    case AppBuildRepositoryProblem.NotPrivate:
      return "The repository is public. Make it private on GitHub.";
    case AppBuildRepositoryProblem.IsTemplate:
      return "The repository is a template repository. Disable the template setting on GitHub.";
    case AppBuildRepositoryProblem.WrongTemplate: {
      const template = templateName(targetId);
      return template
        ? `The repository was not made from the ${template} template. Make a new repository from the template.`
        : "The repository was not made from the correct template. Make a new repository from the template.";
    }
    default:
      return "The repository did not pass a check.";
  }
}

export function runStateLabel(state: AppBuildRunState | undefined): string {
  switch (state) {
    case AppBuildRunState.Queued:
      return "Waiting";
    case AppBuildRunState.Running:
      return "Running";
    case AppBuildRunState.Succeeded:
      return "Succeeded";
    case AppBuildRunState.Failed:
      return "Failed";
    case AppBuildRunState.Cancelled:
      return "Canceled";
    case AppBuildRunState.Unknown:
    default:
      return "Unknown";
  }
}

/** The state of a part of a build or of a step in it. */
export function jobStateLabel(state: AppBuildJobState | undefined): string {
  switch (state) {
    case AppBuildJobState.Queued:
      return "Waiting";
    case AppBuildJobState.Running:
      return "Running";
    case AppBuildJobState.Succeeded:
      return "Succeeded";
    case AppBuildJobState.Failed:
      return "Failed";
    case AppBuildJobState.Cancelled:
      return "Canceled";
    case AppBuildJobState.Skipped:
      return "Skipped";
    case AppBuildJobState.Unknown:
    default:
      return "Unknown";
  }
}

/** When a job started and, once it ended, when it completed. Both are already formatted. */
export function jobTimesText(started: string, completed: string | undefined): string {
  return completed === undefined
    ? `Started ${started}.`
    : `Started ${started}. Completed ${completed}.`;
}

/** What stands in the place of a build's steps while GitHub has none to show. */
export function noStepsText(state: AppBuildRunState | undefined): string {
  return isInProgress(state)
    ? "The build did not start yet."
    : "GitHub has no steps for this build.";
}

/** What stands in the place of a build's files while it has none. */
export function noFilesText(state: AppBuildRunState | undefined): string {
  if (isInProgress(state)) return "No files yet. The files show here when the build is complete.";
  switch (state) {
    case AppBuildRunState.Succeeded:
      return "This build made no files.";
    case AppBuildRunState.Unknown:
      return "GitHub has no files for this build.";
    default:
      return "This build made no files. Start a new build.";
  }
}

/**
 * `until` is the date GitHub deletes the file, already formatted, or undefined when GitHub gave
 * none.
 */
export function fileKeptText(until: string | undefined): string {
  return until === undefined
    ? "GitHub keeps this file for a limited time."
    : `GitHub keeps this file until ${until}.`;
}

/**
 * Beside a file made before the build's last run on GitHub. It says nothing of the steps shown: a
 * step that was not run again is still shown, and can be the one that made the file.
 */
export function fileEarlierAttemptText(): string {
  return "This file was made before the build was run again on GitHub.";
}

export function fileExpiredText(): string {
  return "GitHub deleted this file. Start a new build to make the file again.";
}

export function inputLabel(targetId: string | undefined, name: string | undefined): string {
  if (targetId === "aaps" && name === "version") return "AAPS version";
  if (targetId === "aaps" && name === "variant") return "Variant";
  return name ?? "";
}

export function inputHelpText(
  targetId: string | undefined,
  name: string | undefined
): string | undefined {
  if (targetId === "aaps" && name === "version")
    return "Type latest, or the tag of an AAPS release.";
  if (targetId === "aaps" && name === "variant") return "Use fullRelease for the usual AAPS app.";
  return undefined;
}

export function newPasswordText(problem: NewPasswordProblem): string {
  switch (problem) {
    case "too_short":
      return "The password must have 8 or more characters.";
    case "mismatch":
      return "The passwords are not the same.";
    case "not_printable_ascii":
      return "Use only the letters a to z and A to Z, the digits 0 to 9, and symbols such as ! ? #. Do not use spaces, accented letters or the | character.";
  }
}

export function importProblemText(problem: ImportProblem, aliases?: string[]): string {
  switch (problem) {
    case "not_keystore":
      return "This file is not a keystore file.";
    case "too_large":
      return "This file is too large to be a signing keystore.";
    case "empty":
      return "Type the keystore password, the alias and the key password.";
    case "contains_pipe":
      return "The passwords and the alias cannot contain the | character.";
    case "wrong_store_password":
      return "The keystore password is not correct.";
    case "alias_not_found":
      return aliases?.length
        ? `The keystore has no key with this alias. Aliases in the file: ${aliases.join(", ")}.`
        : "The keystore has no key with this alias.";
    case "wrong_key_password":
      return "The key password is not correct.";
  }
}

/**
 * After a refusal that a retry cannot fix, the sealed value is gone and the key must be chosen
 * again.
 */
export function chooseKeyAgainText(newKey: boolean): string {
  return newKey
    ? "Select Import my key, and import the backup file that you downloaded."
    : "Select Import my key, and choose the keystore file again.";
}
