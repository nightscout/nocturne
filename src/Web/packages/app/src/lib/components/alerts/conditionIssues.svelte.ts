import type { AlertRuleSettingOptionsResponse, RustValidationIssue } from "@nocturne/api-client";
import { errorIssues } from "#lib/forms/submit-error.js";
import {
  renotifyAfterSentence,
  renotifyIntervalSentence,
  renotifyLevelSentence,
  renotifyStepsSentence,
} from "./renotifyText.svelte";

/** The limits the engine holds a repeat to; absent until the setting options load. */
type Options = AlertRuleSettingOptionsResponse | undefined;
/** What is wrong with a condition, and what to do about it where the first does not say so. */
interface IssueText {
  wrong: string;
  fix?: string;
}
type Sentence = string | IssueText | ((options: Options) => string);

const MALFORMED = "Part of this rule's conditions is malformed, so it cannot be saved.";
const STORED_MALFORMED: IssueText = {
  wrong: "Part of this rule's conditions is malformed, so the rule cannot run as set.",
  fix: "Edit its conditions and save it.",
};

/**
 * Sentences for a stored issue in a tree other than the rule's own conditions, by the issue's
 * scope, so the person knows which part to open. The rule still sends alerts.
 */
const PART_SENTENCES: Record<string, { lead: string; oldFormat: IssueText; fix: string }> = {
  auto_resolve: {
    lead: "The auto-resolve conditions of this rule cannot run as set.",
    oldFormat: {
      wrong: "The auto-resolve conditions of this rule were saved in an old format.",
      fix: "Set them again and save the rule.",
    },
    fix: "Edit the auto-resolve conditions and save the rule.",
  },
  snooze: {
    lead: "The smart snooze conditions of this rule cannot run as set.",
    oldFormat: {
      wrong: "The smart snooze conditions of this rule were saved in an old format.",
      fix: "Set them again and save the rule.",
    },
    fix: "Edit the smart snooze conditions and save the rule.",
  },
};

/**
 * Sentences for an issue in one of the `PART_SENTENCES` trees where the sentence for the rule's own
 * conditions says that the rule cannot alert, which is not so for these.
 */
const PART_ISSUE_MESSAGES: Record<string, Sentence> = {
  "not_found:alert_id": {
    wrong: "An alert-state condition uses a rule that does not exist.",
    fix: "Choose another rule, or remove the condition.",
  },
};

const RENOTIFY_MALFORMED =
  "The repeat settings of this rule are malformed, so they cannot be saved.";
const RENOTIFY_INTERVAL_RANGE = (options: Options): string =>
  renotifyIntervalSentence(options, "out_of_range");
const RENOTIFY_INTERVAL_WHOLE = (options: Options): string =>
  renotifyIntervalSentence(options, "not_whole");
const RENOTIFY_AFTER_RANGE = (options: Options): string =>
  renotifyAfterSentence(options, "out_of_range");
const RENOTIFY_AFTER_WHOLE = (options: Options): string =>
  renotifyAfterSentence(options, "not_whole");
const RENOTIFY_LEVEL_RANGE = (options: Options): string =>
  renotifyLevelSentence(options, "out_of_range");
const RENOTIFY_LEVEL_WHOLE = (options: Options): string =>
  renotifyLevelSentence(options, "not_whole");

/**
 * Sentences for the issues reported under the `renotify` scope (docs/alerts/engine-semantics.md
 * §6.5.7), by reason and field, then by reason.
 */
const RENOTIFY_MESSAGES: Record<string, Sentence> = {
  "out_of_range:interval_minutes": RENOTIFY_INTERVAL_RANGE,
  "invalid_field:interval_minutes": RENOTIFY_INTERVAL_WHOLE,
  "field_missing:interval_minutes": RENOTIFY_INTERVAL_WHOLE,
  "out_of_range:after": RENOTIFY_AFTER_RANGE,
  "invalid_field:after": RENOTIFY_AFTER_WHOLE,
  "field_missing:after": RENOTIFY_AFTER_WHOLE,
  "out_of_range:level": RENOTIFY_LEVEL_RANGE,
  "invalid_field:level": RENOTIFY_LEVEL_WHOLE,
  "field_missing:level": RENOTIFY_LEVEL_WHOLE,
  "not_increasing:after": "Each repeat step must start after more repeats than the step before it.",
  "not_increasing:level": "Each repeat step must use a higher level than the step before it.",
  "too_many:steps": renotifyStepsSentence,
  unknown_field:
    "The repeat settings of this rule have a setting that Nocturne does not know, so they cannot be saved.",
};

const STORED_RENOTIFY_LEAD =
  "The repeat settings of this rule cannot run as set, so the alert does not repeat.";
const STORED_RENOTIFY_FIX = "Edit the repeat settings and save the rule.";

/**
 * Sentences for the reason codes a rule save is rejected with (docs/alerts/engine-semantics.md
 * §1.4). A code arrives with a field or without one; the field-specific form wins.
 */
const ISSUE_MESSAGES: Record<string, string | IssueText> = {
  "list_empty:conditions": "Every group needs at least one condition.",
  "field_missing:operator": {
    wrong: "A condition has no comparison chosen.",
    fix: "Pick one and save again.",
  },
  "unknown_value:operator": {
    wrong: "A condition has a comparison that is not recognized.",
    fix: "Pick one from the list and save again.",
  },
  "field_missing:state":
    "An alert-state condition needs a state: firing, delivered, unacknowledged or acknowledged.",
  "unknown_value:state":
    "An alert-state condition needs a state: firing, delivered, unacknowledged or acknowledged.",
  "invalid_field:alert_id": "An alert-state condition needs a rule chosen.",
  "invalid_field:tracker_definition_id": "A tracker condition needs a tracker chosen.",
  "invalid_field:timezone": {
    wrong: "A time-of-day condition has a time zone that is not recognized.",
    fix: "Pick one from its time zone list, or clear it to use the profile's, and save again.",
  },
  minutes_not_positive: "A “for at least” duration must be 1 minute or more.",
  "minutes_not_positive:timeout_minutes":
    "A signal loss condition needs a time without readings of 1 minute or more.",
  "minutes_not_positive:within_minutes":
    "A predicted glucose condition needs to look ahead 1 minute or more.",
  minutes_negative: {
    wrong:
      "A condition compares a time since something against a negative number of minutes, so it would be the same every time it is checked.",
    fix: "Use 0 or more.",
  },
  "invalid_field:minutes": "A time in a condition must be a whole number of minutes, 0 or more.",
  unsupported_schema: {
    wrong: "This rule's conditions were saved in an old format.",
    fix: "Set the conditions again and save the rule.",
  },
  "field_missing:child": "A NOT or “for at least” wrapper has nothing inside it.",
  field_missing: {
    wrong: "A condition is missing a setting it needs.",
    fix: "Fill it in and save again.",
  },
  "not_found:alert_id": {
    wrong: "An alert-state condition uses a rule that does not exist, so this rule cannot alert.",
    fix: "Choose another rule, or remove the condition.",
  },
  "field_missing:alert_id": "An alert-state condition needs a rule chosen.",
  "field_missing:tracker_definition_id": "A tracker condition needs a tracker chosen.",
  "field_missing:from": "A time-of-day condition needs both a start and an end time.",
  "field_missing:to": "A time-of-day condition needs both a start and an end time.",
  unknown_value: {
    wrong: "A condition has a choice that is not recognized.",
    fix: "Pick one from its list and save again.",
  },
  invalid_time: "A time-of-day condition needs its times as hours and minutes, like 09:00.",
  empty_window: {
    wrong: "A time-of-day condition starts and ends at the same time, so it would never be true.",
    fix: "Choose different times.",
  },
  "list_empty:buckets": "A glucose bucket condition needs at least one bucket chosen.",
  "list_empty:days": "A day-of-week condition needs at least one day chosen.",
  list_empty: "A condition needs at least one option chosen.",
  margin_negative: "A clear margin must be 0 or more.",
  margin_on_equality: {
    wrong: "A condition that checks for an exact value cannot have a clear margin.",
    fix: "Remove the margin or choose another comparison.",
  },
  "invalid_field:clear_margin": "A clear margin must be a number, 0 or more.",
  margin_past_zero:
    "A clear margin on a rate of change or a glucose change cannot be more than the rate or the change.",
  margin_under_sustained: {
    wrong: "A condition inside “for at least” cannot have a clear margin.",
    fix: "Remove the margin or the “for at least”.",
  },
  selector_conflict:
    "A predicted glucose condition can use one forecast choice only: one curve, the lowest of some curves, or the highest of some curves.",
  "list_empty:min_of": "A “lowest of” forecast needs at least one curve chosen.",
  "list_empty:max_of": "A “highest of” forecast needs at least one curve chosen.",
  "selector_conflict:percent":
    "A reading count condition can compare a number of readings or a percent of readings, not both.",
  "field_missing:count":
    "A reading count condition needs a number of readings or a percent of readings, with a comparison and a value.",
  "invalid_field:count": "A number of readings needs a comparison and a whole number, 0 or more.",
  "invalid_field:percent": "A percent of readings needs a comparison and a number from 0 to 100.",
  "unknown_value:count": "A number of readings needs a comparison and a whole number, 0 or more.",
  "unknown_value:percent": "A percent of readings needs a comparison and a number from 0 to 100.",
  "field_missing:percent": "A percent of readings needs a comparison and a number from 0 to 100.",
  "field_missing:reading":
    "A reading count condition needs a comparison and a glucose level for each reading.",
  "invalid_field:reading":
    "A reading count condition needs a comparison and a glucose level for each reading.",
  "unknown_value:reading":
    "A reading count condition needs a comparison and a glucose level for each reading.",
  window_out_of_range: "A time window must be from 5 to 180 minutes.",
  "field_missing:window_minutes": "A condition on a time window needs the window in minutes.",
  "invalid_field:window_minutes": "A time window must be a whole number of minutes, from 5 to 180.",
  limit_conflict:
    "A glucose condition can compare with a number or with a value such as your target, not both.",
  self_reference: {
    wrong: "A glucose threshold cannot compare the latest glucose with itself.",
    fix: "Choose a number or a target.",
  },
  offset_out_of_range: "The amount added to a target or to the latest glucose is too large.",
  "invalid_field:offset": "The amount added to a target or to the latest glucose must be a number.",
  "unknown_value:fact": {
    wrong: "A glucose condition compares with a value that Nocturne does not know.",
    fix: "Choose one from the list and save again.",
  },
  "field_missing:fact": {
    wrong: "A glucose condition compares with a value, but no value is chosen.",
    fix: "Choose one from the list and save again.",
  },
  pump_mode_category: {
    wrong: "Pump modes cannot be checked with a “State active” condition.",
    fix: "Use a “Pump mode” condition instead.",
  },
  unknown_field:
    "Part of this rule's conditions has a setting its kind of condition does not have, so it cannot be saved.",
  condition_missing: MALFORMED,
  type_missing: MALFORMED,
  unknown_kind: MALFORMED,
  payload_missing: MALFORMED,
  not_an_object: MALFORMED,
  invalid_field: MALFORMED,
  too_deep: MALFORMED,
};

/**
 * What to tell the person when a rule save was rejected for its conditions, or `null` when the
 * rejection was for something else.
 */
export function conditionIssuesMessage(err: unknown, options?: Options): string | null {
  const issues = errorIssues(err);
  if (issues === undefined || issues.length === 0) return null;

  const sentences: string[] = [];
  for (const issue of issues) {
    const sentence = sentenceFor(issue, options);
    if (sentence === undefined) return null;
    sentences.push(textFor(sentence, true));
  }
  return distinct(sentences).join(" ");
}

/**
 * What to tell the reader about a stored rule whose conditions a save would reject, or `null` when
 * there is nothing wrong with them. What to do about it is only for a reader who can change the
 * rule.
 */
export function storedConditionIssuesMessage(
  issues: RustValidationIssue[] | undefined,
  canChange: boolean,
  options?: Options
): string | null {
  if (issues === undefined || issues.length === 0) return null;
  return distinct(issues.flatMap((issue) => storedSentences(issue, canChange, options))).join(" ");
}

/**
 * The sentence for a rule save refused over the repeat interval, to show beside that field, or
 * `null` when the save was refused for something else.
 */
export function renotifyIntervalRefusal(err: unknown, options?: Options): string | null {
  const issue = errorIssues(err)?.find(
    (i) => i.scope === "renotify" && i.field === "interval_minutes"
  );
  const sentence = issue === undefined ? undefined : renotifySentence(issue, options);
  return sentence === undefined ? null : textFor(sentence, true);
}

function textFor({ wrong, fix }: IssueText, canChange: boolean): string {
  return canChange && fix !== undefined ? [wrong, fix].join(" ") : wrong;
}

function storedSentences(
  issue: RustValidationIssue,
  canChange: boolean,
  options: Options
): string[] {
  /** The part, then what is wrong in it, or only what to do when no sentence says what is wrong. */
  const inPart = (lead: string, found: IssueText | undefined, fix: string): string[] => {
    if (found !== undefined) return [lead, textFor(found, canChange)];
    return canChange ? [lead, fix] : [lead];
  };

  if (issue.scope === "renotify")
    return inPart(STORED_RENOTIFY_LEAD, renotifySentence(issue, options), STORED_RENOTIFY_FIX);
  const part =
    issue.scope !== undefined && Object.hasOwn(PART_SENTENCES, issue.scope)
      ? PART_SENTENCES[issue.scope]
      : undefined;
  if (part === undefined)
    return [textFor(sentenceFor(issue, options) ?? STORED_MALFORMED, canChange)];
  if (issue.reason === "unsupported_schema") return [textFor(part.oldFormat, canChange)];
  return inPart(part.lead, sentenceFor(issue, options), part.fix);
}

/** The sentence for one reason code, and the field it is on when there is one. */
export function conditionIssueSentence(
  reason: string,
  field: string | undefined,
  canChange: boolean
): string | undefined {
  const sentence = sentenceFor({ reason, field }, undefined);
  return sentence === undefined ? undefined : textFor(sentence, canChange);
}

function distinct(sentences: string[]): string[] {
  return sentences.filter((sentence, i) => sentences.indexOf(sentence) === i);
}

function sentenceFor(issue: RustValidationIssue, options: Options): IssueText | undefined {
  if (issue.scope === "renotify")
    return renotifySentence(issue, options) ?? { wrong: RENOTIFY_MALFORMED };
  const inPart =
    issue.scope !== undefined && Object.hasOwn(PART_SENTENCES, issue.scope)
      ? lookup(PART_ISSUE_MESSAGES, issue, options)
      : undefined;
  return inPart ?? lookup(ISSUE_MESSAGES, issue, options);
}

function renotifySentence(issue: RustValidationIssue, options: Options): IssueText | undefined {
  return lookup(RENOTIFY_MESSAGES, issue, options);
}

function lookup(
  messages: Record<string, Sentence>,
  issue: RustValidationIssue,
  options: Options
): IssueText | undefined {
  const reason = issue.reason;
  const key = reason && issue.field ? `${reason}:${issue.field}` : undefined;
  const found =
    (key !== undefined && Object.hasOwn(messages, key) ? messages[key] : undefined) ??
    (reason !== undefined && Object.hasOwn(messages, reason) ? messages[reason] : undefined);
  const text = typeof found === "function" ? found(options) : found;
  return typeof text === "string" ? { wrong: text } : text;
}
