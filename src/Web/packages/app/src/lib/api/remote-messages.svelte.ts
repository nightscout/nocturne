/**
 * The sentences the remote functions and hooks send to the page. SvelteKit fixes the names of those
 * files, so wuchale cannot read them; the `locale` hook runs each request in its reader's language,
 * so a function called there answers in it.
 */

/** Shown for a failure that names no reason. */
export function unexpectedError(): string {
  return "Nocturne could not do this. Try again.";
}

export function clockNotLoaded(): string {
  return "Could not load the clock. Try again.";
}

export function goalReportFailed(): string {
  return "Could not get the chart of this goal. Try again.";
}

export function dateRangeTooLong(): string {
  return "The date range is too long. Select a shorter range.";
}

export function invalidDate(): string {
  return "The date is not valid. Select another date.";
}

export function issueNeedsTitleAndDescription(): string {
  return "Enter a title and a description.";
}

export function supportNotSetUp(): string {
  return "The support team of this server cannot receive messages from Nocturne.";
}

export function issueNotSent(): string {
  return "Could not send your issue. Try again.";
}

export function linkImageMissing(): string {
  return "An image is missing.";
}

export function linkYearInvalid(): string {
  return "The year is not valid.";
}

export function linkKindInvalid(): string {
  return "The link type is not valid.";
}

export function linkNotMade(): string {
  return "Could not make the link. Try again.";
}

export function comparisonsNotLoaded(): string {
  return "Could not load the comparison results. Try again.";
}

export function comparisonNotFound(): string {
  return "This comparison no longer exists.";
}

export function comparisonNotRun(): string {
  return "Could not run the test. Try again.";
}

export function entryNotDeleted(): string {
  return "Could not delete the entry. Try again.";
}
