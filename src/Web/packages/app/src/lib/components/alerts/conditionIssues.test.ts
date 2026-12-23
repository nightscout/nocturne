import { describe, it, expect } from "vitest";
import {
  conditionIssueSentence,
  conditionIssuesMessage,
  renotifyIntervalRefusal,
  storedConditionIssuesMessage,
} from "./conditionIssues.svelte";
import {
  ALERT_SETTING_OPTIONS as limits,
  TIGHT_ALERT_SETTING_OPTIONS as tight,
} from "#lib/test-stubs/alert-setting-options.js";
import type { RustValidationIssue } from "@nocturne/api-client";

const rejected = (status: number, issues: RustValidationIssue[]) => ({
  status,
  body: { message: "The rule's conditions cannot be saved.", issues },
});

const issue = (reason: string, field?: string): RustValidationIssue => ({
  scope: "condition",
  path: "root",
  reason,
  field,
});

describe("conditionIssuesMessage", () => {
  it("turns a condition rejection into sentences, once each", () => {
    expect(
      conditionIssuesMessage(
        rejected(400, [
          issue("list_empty", "conditions"),
          issue("minutes_not_positive", "minutes"),
          issue("list_empty", "conditions"),
        ])
      )
    ).toBe(
      "Every group needs at least one condition. A “for at least” duration must be 1 minute or more."
    );
  });

  it("says what is wrong with a limit from a fact", () => {
    expect(conditionIssuesMessage(rejected(400, [issue("limit_conflict", "value_from")]))).toBe(
      "A glucose condition can compare with a number or with a value such as your target, not both."
    );
    expect(conditionIssuesMessage(rejected(400, [issue("self_reference", "value_from")]))).toBe(
      "A glucose threshold cannot compare the latest glucose with itself. Choose a number or a target."
    );
    expect(conditionIssuesMessage(rejected(400, [issue("offset_out_of_range", "offset")]))).toBe(
      "The amount added to a target or to the latest glucose is too large."
    );
    expect(conditionIssuesMessage(rejected(400, [issue("unknown_value", "fact")]))).toBe(
      "A glucose condition compares with a value that Nocturne does not know. Choose one from the list and save again."
    );
  });

  it("prefers the field-specific sentence", () => {
    expect(conditionIssuesMessage(rejected(400, [issue("invalid_field", "alert_id")]))).toBe(
      "An alert-state condition needs a rule chosen."
    );
    expect(conditionIssuesMessage(rejected(400, [issue("invalid_field", "timezone")]))).toBe(
      "A time-of-day condition has a time zone that is not recognized. Pick one from its time zone list, or clear it to use the profile's, and save again."
    );
    expect(conditionIssuesMessage(rejected(400, [issue("invalid_field", "value")]))).toBe(
      "Part of this rule's conditions is malformed, so it cannot be saved."
    );
  });

  it("has a sentence for every reason the engine reports", () => {
    for (const [reason, field] of [
      ["unknown_field", undefined],
      ["field_missing", "value"],
      ["field_missing", "operator"],
      ["unsupported_schema", "schema_version"],
      ["invalid_field", "minutes"],
      ["field_missing", "state"],
      ["field_missing", "child"],
      ["unknown_value", "bucket"],
      ["unknown_value", "operator"],
      ["unknown_value", "mode"],
      ["list_empty", "conditions"],
      ["invalid_time", "from"],
      ["empty_window", undefined],
      ["list_empty", "days"],
      ["pump_mode_category", "category"],
      ["minutes_not_positive", "timeout_minutes"],
      ["minutes_not_positive", "within_minutes"],
      ["minutes_negative", "minutes"],
      ["margin_negative", "clear_margin"],
      ["margin_on_equality", "clear_margin"],
      ["margin_past_zero", "clear_margin"],
      ["margin_under_sustained", "clear_margin"],
      ["selector_conflict", "min_of"],
      ["selector_conflict", "max_of"],
      ["list_empty", "min_of"],
      ["list_empty", "max_of"],
      ["unknown_value", "curve"],
      ["unknown_value", "of"],
      ["selector_conflict", "percent"],
      ["field_missing", "count"],
      ["field_missing", "reading"],
      ["invalid_field", "count"],
      ["invalid_field", "percent"],
      ["window_out_of_range", "window_minutes"],
      ["field_missing", "window_minutes"],
      ["invalid_field", "window_minutes"],
    ] as const) {
      expect(
        conditionIssuesMessage(rejected(400, [issue(reason, field)])),
        `${reason}:${field}`
      ).not.toBeNull();
    }
    expect(conditionIssuesMessage(rejected(400, [issue("list_empty", "buckets")]))).toBe(
      "A glucose bucket condition needs at least one bucket chosen."
    );
    expect(conditionIssuesMessage(rejected(400, [issue("margin_negative", "clear_margin")]))).toBe(
      "A clear margin must be 0 or more."
    );
    expect(conditionIssuesMessage(rejected(400, [issue("invalid_field", "clear_margin")]))).toBe(
      "A clear margin must be a number, 0 or more."
    );
    expect(conditionIssuesMessage(rejected(400, [issue("margin_past_zero", "clear_margin")]))).toBe(
      "A clear margin on a rate of change or a glucose change cannot be more than the rate or the change."
    );
    expect(
      conditionIssuesMessage(rejected(400, [issue("margin_under_sustained", "clear_margin")]))
    ).toBe(
      "A condition inside “for at least” cannot have a clear margin. Remove the margin or the “for at least”."
    );
    expect(
      conditionIssuesMessage(
        rejected(400, [issue("field_missing", "from"), issue("field_missing", "to")])
      )
    ).toBe("A time-of-day condition needs both a start and an end time.");
    expect(conditionIssuesMessage(rejected(400, [issue("selector_conflict", "max_of")]))).toBe(
      "A predicted glucose condition can use one forecast choice only: one curve, the lowest of some curves, or the highest of some curves."
    );
    expect(conditionIssuesMessage(rejected(400, [issue("list_empty", "min_of")]))).toBe(
      "A “lowest of” forecast needs at least one curve chosen."
    );
  });

  it("says what is wrong with a condition on a time window", () => {
    expect(
      conditionIssuesMessage(rejected(400, [issue("window_out_of_range", "window_minutes")]))
    ).toBe("A time window must be from 5 to 180 minutes.");
    expect(conditionIssuesMessage(rejected(400, [issue("selector_conflict", "percent")]))).toBe(
      "A reading count condition can compare a number of readings or a percent of readings, not both."
    );
    expect(conditionIssuesMessage(rejected(400, [issue("field_missing", "count")]))).toBe(
      "A reading count condition needs a number of readings or a percent of readings, with a comparison and a value."
    );
    expect(conditionIssuesMessage(rejected(400, [issue("invalid_field", "count")]))).toBe(
      "A number of readings needs a comparison and a whole number, 0 or more."
    );
    expect(conditionIssuesMessage(rejected(400, [issue("invalid_field", "percent")]))).toBe(
      "A percent of readings needs a comparison and a number from 0 to 100."
    );
    expect(conditionIssuesMessage(rejected(400, [issue("unknown_value", "reading")]))).toBe(
      "A reading count condition needs a comparison and a glucose level for each reading."
    );
  });

  it("tells the person to save again a condition stored in an old format", () => {
    expect(
      conditionIssuesMessage(rejected(400, [issue("unsupported_schema", "schema_version")]))
    ).toBe(
      "This rule's conditions were saved in an old format. Check the conditions and save the rule again."
    );
    expect(
      storedConditionIssuesMessage([issue("unsupported_schema", "schema_version")], true)
    ).toBe(
      "This rule's conditions were saved in an old format. Check the conditions and save the rule again."
    );
  });

  it("says a condition's time must be whole minutes", () => {
    expect(conditionIssuesMessage(rejected(400, [issue("invalid_field", "minutes")]))).toBe(
      "A time in a condition must be a whole number of minutes, 0 or more."
    );
  });

  it("leaves other rejections to the caller", () => {
    expect(conditionIssuesMessage(rejected(400, [issue("Unknown tracker definition")]))).toBeNull();
    expect(conditionIssuesMessage(rejected(400, []))).toBeNull();
    expect(conditionIssuesMessage({ status: 500, body: { message: "Boom" } })).toBeNull();
    expect(conditionIssuesMessage(new Error("offline"))).toBeNull();
  });

  it("does not read a prototype key as a reason it has copy for", () => {
    expect(conditionIssuesMessage(rejected(400, [issue("constructor")]))).toBeNull();
  });
});

const repeatIssue = (reason: string, field?: string, path = "renotify"): RustValidationIssue => ({
  scope: "renotify",
  path,
  reason,
  field,
});

describe("repeat issues", () => {
  const intervalSentence = `The minutes between alerts must be a whole number from ${limits.minRenotifyIntervalMinutes} to ${limits.maxRenotifyIntervalMinutes}.`;

  it("says what is wrong with each part of a refused repeat, with the limits the engine serves", () => {
    for (const [reason, field, sentence] of [
      ["out_of_range", "interval_minutes", intervalSentence],
      ["invalid_field", "interval_minutes", intervalSentence],
      ["field_missing", "interval_minutes", intervalSentence],
      [
        "out_of_range",
        "after",
        `Each repeat step needs a whole number of repeats, ${limits.minRenotifyStepAfter} or more.`,
      ],
      [
        "field_missing",
        "level",
        `Each repeat step needs a level from ${limits.minRenotifyLevel} to ${limits.maxRenotifyLevel}.`,
      ],
      [
        "not_increasing",
        "after",
        "Each repeat step must start after more repeats than the step before it.",
      ],
      [
        "not_increasing",
        "level",
        "Each repeat step must use a higher level than the step before it.",
      ],
      ["too_many", "steps", `An alert can have ${limits.maxRenotifySteps} repeat steps at most.`],
      [
        "unknown_field",
        undefined,
        "The repeat settings of this rule have a setting that Nocturne does not know, so they cannot be saved.",
      ],
      [
        "invalid_field",
        "steps",
        "The repeat settings of this rule are malformed, so they cannot be saved.",
      ],
    ] as const) {
      expect(conditionIssuesMessage(rejected(400, [repeatIssue(reason, field)]), limits)).toBe(
        sentence
      );
    }
  });

  it("states the limits it is given, not fixed numbers", () => {
    const interval = "The minutes between alerts must be a whole number from 3 to 30.";
    const level = "Each repeat step needs a level from 2 to 4.";
    for (const [reason, field, sentence] of [
      ["out_of_range", "interval_minutes", interval],
      ["invalid_field", "interval_minutes", interval],
      ["field_missing", "interval_minutes", interval],
      ["out_of_range", "level", level],
      ["invalid_field", "level", level],
      ["out_of_range", "after", "Each repeat step needs a whole number of repeats, 4 or more."],
      ["too_many", "steps", "An alert can have 2 repeat steps at most."],
    ] as const) {
      expect(conditionIssuesMessage(rejected(400, [repeatIssue(reason, field)]), tight)).toBe(
        sentence
      );
    }
  });

  it("says a single step is the most in the singular", () => {
    expect(
      conditionIssuesMessage(rejected(400, [repeatIssue("too_many", "steps")]), {
        ...tight,
        maxRenotifySteps: 1,
      })
    ).toBe("An alert can have 1 repeat step at most.");
  });

  it("says only what is true of the reason before the limits have loaded", () => {
    for (const [reason, field, sentence] of [
      ["out_of_range", "interval_minutes", "The minutes between alerts are out of range."],
      ["invalid_field", "interval_minutes", "The minutes between alerts must be a whole number."],
      ["field_missing", "interval_minutes", "The minutes between alerts must be a whole number."],
      ["out_of_range", "level", "A repeat step has a level that is out of range."],
      ["field_missing", "level", "Each repeat step needs a whole number for its level."],
      ["invalid_field", "level", "Each repeat step needs a whole number for its level."],
      ["out_of_range", "after", "A repeat step has a number of repeats that is out of range."],
      ["field_missing", "after", "Each repeat step needs a whole number of repeats."],
      ["too_many", "steps", "An alert has too many repeat steps."],
    ] as const) {
      expect(conditionIssuesMessage(rejected(400, [repeatIssue(reason, field)]))).toBe(sentence);
    }
  });

  it("gives the refusal of the interval, and only that, for the field", () => {
    for (const reason of ["out_of_range", "invalid_field", "field_missing"]) {
      expect(
        renotifyIntervalRefusal(rejected(400, [repeatIssue(reason, "interval_minutes")]), limits)
      ).toBe(intervalSentence);
    }
    expect(
      renotifyIntervalRefusal(
        rejected(400, [repeatIssue("out_of_range", "after", "renotify.steps[0]")]),
        limits
      )
    ).toBeNull();
    expect(
      renotifyIntervalRefusal(rejected(400, [issue("out_of_range", "interval_minutes")]), limits)
    ).toBeNull();
    expect(renotifyIntervalRefusal(new Error("offline"), limits)).toBeNull();
    expect(
      renotifyIntervalRefusal(
        rejected(400, [
          repeatIssue("not_increasing", "level", "renotify.steps[1]"),
          repeatIssue("out_of_range", "interval_minutes"),
        ]),
        limits
      )
    ).toBe(intervalSentence);
  });

  it("reads a repeat issue by its scope, not as a condition issue", () => {
    expect(
      conditionIssuesMessage(
        rejected(400, [repeatIssue("field_missing", "after", "renotify.steps[0]")])
      )
    ).toBe("Each repeat step needs a whole number of repeats.");
  });

  it("names the repeat settings of a stored rule before what is wrong in them", () => {
    expect(
      storedConditionIssuesMessage(
        [repeatIssue("not_increasing", "level", "renotify.steps[1]")],
        true
      )
    ).toBe(
      "The repeat settings of this rule cannot run as set, so the alert does not repeat. Each repeat step must use a higher level than the step before it."
    );
    expect(storedConditionIssuesMessage([repeatIssue("not_an_object")], true)).toBe(
      "The repeat settings of this rule cannot run as set, so the alert does not repeat. Edit the repeat settings and save the rule."
    );
  });

  it("names the limits in a stored repeat that is out of range", () => {
    expect(
      storedConditionIssuesMessage([repeatIssue("out_of_range", "interval_minutes")], true, tight)
    ).toBe(
      "The repeat settings of this rule cannot run as set, so the alert does not repeat. The minutes between alerts must be a whole number from 3 to 30."
    );
  });
});

describe("storedConditionIssuesMessage for a deleted rule", () => {
  it("says which part of the rule uses a rule that does not exist", () => {
    const gone = { ...issue("not_found", "alert_id"), scope: "auto_resolve" };
    expect(storedConditionIssuesMessage([gone], false)).toBe(
      "The auto-resolve conditions of this rule cannot run as set. An alert-state condition uses a rule that does not exist."
    );
    expect(storedConditionIssuesMessage([gone], true)).toContain(
      "Choose another rule, or remove the condition."
    );
  });

  it("does not say that a rule cannot alert when a save is refused for its auto-resolve or snooze", () => {
    for (const scope of ["auto_resolve", "snooze"]) {
      const gone = { ...issue("not_found", "alert_id"), scope };
      expect(conditionIssuesMessage(rejected(400, [gone]))).toBe(
        "An alert-state condition uses a rule that does not exist. Choose another rule, or remove the condition."
      );
    }
  });
});

describe("conditionIssueSentence", () => {
  it("gives the sentence for a reason and field", () => {
    expect(conditionIssueSentence("margin_under_sustained", "clear_margin", true)).toBe(
      conditionIssuesMessage(rejected(400, [issue("margin_under_sustained", "clear_margin")]))
    );
  });
});

describe("storedConditionIssuesMessage", () => {
  it("says that a rule reads a rule that is gone, and what to do only to who can change it", () => {
    const gone = [issue("not_found", "alert_id")];
    expect(storedConditionIssuesMessage(gone, false)).toBe(
      "An alert-state condition uses a rule that does not exist, so this rule cannot alert."
    );
    expect(storedConditionIssuesMessage(gone, true)).toContain(
      "Choose another rule, or remove the condition."
    );
  });

  it("says nothing about a stored rule with no issues", () => {
    expect(storedConditionIssuesMessage(undefined, true)).toBeNull();
    expect(storedConditionIssuesMessage([], true)).toBeNull();
  });

  it("describes every issue, including ones it has no sentence for", () => {
    expect(
      storedConditionIssuesMessage([issue("field_missing", "value"), issue("constructor")], true)
    ).toBe(
      "A condition is missing a setting it needs. Fill it in and save again. Part of this rule's conditions is malformed, so the rule cannot run as set. Edit its conditions and save it."
    );
  });

  it("names the auto-resolve or smart snooze conditions when they were saved in an old format", () => {
    expect(
      storedConditionIssuesMessage(
        [
          {
            scope: "auto_resolve",
            path: "auto_resolve",
            reason: "unsupported_schema",
            field: "schema_version",
          },
        ],
        true
      )
    ).toBe(
      "The auto-resolve conditions of this rule were saved in an old format. Check them and save the rule again."
    );
    expect(
      storedConditionIssuesMessage(
        [
          {
            scope: "snooze",
            path: "snooze[0]",
            reason: "unsupported_schema",
            field: "schema_version",
          },
        ],
        true
      )
    ).toBe(
      "The smart snooze conditions of this rule were saved in an old format. Check them and save the rule again."
    );
  });

  it("names the part before what is wrong in it", () => {
    expect(
      storedConditionIssuesMessage(
        [
          { scope: "auto_resolve", path: "auto_resolve", reason: "field_missing", field: "value" },
          { scope: "snooze", path: "snooze[0]", reason: "constructor" },
        ],
        true
      )
    ).toBe(
      "The auto-resolve conditions of this rule cannot run as set. A condition is missing a setting it needs. Fill it in and save again. The smart snooze conditions of this rule cannot run as set. Edit the smart snooze conditions and save the rule."
    );
  });

  it("tells a reader who cannot change the rule what is wrong, and not what to do", () => {
    const auto = { scope: "auto_resolve", path: "auto_resolve" };
    const snooze = { scope: "snooze", path: "snooze[0]" };
    for (const [issues, sentence] of [
      [[issue("field_missing", "value")], "A condition is missing a setting it needs."],
      [[issue("list_empty", "days")], "A day-of-week condition needs at least one day chosen."],
      [
        [issue("constructor")],
        "Part of this rule's conditions is malformed, so the rule cannot run as set.",
      ],
      [
        [issue("unsupported_schema", "schema_version")],
        "This rule's conditions were saved in an old format.",
      ],
      [
        [{ ...auto, reason: "unsupported_schema", field: "schema_version" }],
        "The auto-resolve conditions of this rule were saved in an old format.",
      ],
      [
        [{ ...snooze, reason: "constructor" }],
        "The smart snooze conditions of this rule cannot run as set.",
      ],
      [
        [{ ...auto, reason: "field_missing", field: "value" }],
        "The auto-resolve conditions of this rule cannot run as set. A condition is missing a setting it needs.",
      ],
      [
        [repeatIssue("not_an_object")],
        "The repeat settings of this rule cannot run as set, so the alert does not repeat.",
      ],
      [
        [repeatIssue("not_increasing", "level", "renotify.steps[1]")],
        "The repeat settings of this rule cannot run as set, so the alert does not repeat. Each repeat step must use a higher level than the step before it.",
      ],
    ] as [RustValidationIssue[], string][]) {
      expect(storedConditionIssuesMessage(issues, false)).toBe(sentence);
    }
  });

  it("keeps each instruction beside what it corrects when two issues need the same one", () => {
    expect(
      storedConditionIssuesMessage(
        [issue("unknown_value", "fact"), issue("field_missing", "fact")],
        true
      )
    ).toBe(
      "A glucose condition compares with a value that Nocturne does not know. Choose one from the list and save again. A glucose condition compares with a value, but no value is chosen. Choose one from the list and save again."
    );
  });
});
