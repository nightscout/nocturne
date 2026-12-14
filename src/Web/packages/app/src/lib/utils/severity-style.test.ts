import { describe, expect, it } from "vitest";
import { NotificationUrgency } from "#lib/api/index.js";
import { alertLevel, loudLevel, SEVERITY_STYLES, severityStyle } from "./severity-style.js";

describe("severity style", () => {
  it.each([
    [NotificationUrgency.Info, "info"],
    [NotificationUrgency.Warn, "warn"],
    [NotificationUrgency.Hazard, "hazard"],
    [NotificationUrgency.Urgent, "urgent"],
  ] as const)("draws %s at its own level", (urgency, level) => {
    expect(alertLevel(urgency)).toBe(level);
    expect(severityStyle(urgency)).toBe(SEVERITY_STYLES[level]);
    expect(severityStyle(urgency).text).toBe(`text-severity-${level}`);
    expect(severityStyle(urgency).tint).toContain(`bg-severity-${level}/10`);
  });

  it.each([null, undefined])("draws %s in the neutral style", (urgency) => {
    expect(alertLevel(urgency)).toBe("none");
    expect(severityStyle(urgency)).toBe(SEVERITY_STYLES.none);
    expect(severityStyle(urgency).tint).not.toContain("severity");
    expect(severityStyle(urgency).fill).not.toContain("severity");
  });
});

describe("severity style edges", () => {
  it("draws an urgency outside the enum in the neutral style", () => {
    expect(alertLevel("Unheard" as NotificationUrgency)).toBe("none");
  });

  it("keeps Info neutral where only a warning or worse stands out", () => {
    expect(loudLevel(NotificationUrgency.Info)).toBe("none");
    expect(loudLevel(null)).toBe("none");
    expect(loudLevel(NotificationUrgency.Warn)).toBe("warn");
    expect(loudLevel(NotificationUrgency.Urgent)).toBe("urgent");
  });

  it("gives each level a border-and-background card style that leaves the text alone", () => {
    expect(SEVERITY_STYLES.hazard.card).toBe("border-severity-hazard bg-severity-hazard/10");
    expect(SEVERITY_STYLES.none.card).not.toContain("severity");
    expect(SEVERITY_STYLES.urgent.card).not.toContain("text-");
  });
});
