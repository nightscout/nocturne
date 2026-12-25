import { describe, expect, it } from "vitest";
import { readFileSync } from "node:fs";
import ts from "typescript";
import { MissingTherapySetting } from "@nocturne/api-client";
import { forEachCodeNode, parseTypeScript } from "#lib/test-utils/source-parse.js";
import { extractable } from "#lib/test-utils/wuchale-extract.js";
import {
  isProfileSetting,
  missingSettingInfo,
  missingSettingLabels,
  missingTherapySettingCopy,
  type ProfileManager,
} from "#lib/utils/missing-therapy-setting.svelte.js";

const SETTINGS = Object.values<MissingTherapySetting>(MissingTherapySetting);

const OWNER = ["*"];
const THERAPY_WRITER = ["glucose.read", "therapy.readwrite"];
const VIEWER = ["glucose.read", "therapy.read"];

const GLOOKO: ProfileManager = { app: "Glooko", imported: false, profileName: "Work days" };
const UNNAMED: ProfileManager = { app: null, imported: false, profileName: null };

const IMPORTED: ProfileManager = { app: null, imported: true, profileName: "Default" };

const PROFILE_SETTINGS = [
  MissingTherapySetting.CarbRatio,
  MissingTherapySetting.Sensitivity,
  MissingTherapySetting.BasalSchedule,
  MissingTherapySetting.Targets,
];
const OTHER_SETTINGS = [
  MissingTherapySetting.InsulinActionTime,
  MissingTherapySetting.AbsorptionRate,
];

const CANNOT_SET: [string, readonly string[] | undefined][] = [
  ["a member with read access", ["glucose.read", "treatments.read", "therapy.read"]],
  ["a member who writes other records", ["treatments.readwrite", "devices.readwrite"]],
  ["a share link with one category", ["glucose.read"]],
  ["a reader with no scopes", []],
  ["a reader whose scopes are unknown", undefined],
];

const HERE = { enteredHere: true, profileName: null } as const;

describe("missingTherapySettingCopy", () => {
  describe.each(CANNOT_SET)("for %s", (_reader, granted) => {
    it.each(SETTINGS)("names %s and gives no instruction or link", (setting) => {
      const copy = missingTherapySettingCopy(setting, granted, HERE);

      expect(copy.label).toMatch(/^No /);
      expect(copy.forecastOff).toMatch(/^Forecast off: no .+ set\.$/);
      expect(copy.fix).toBeNull();
      expect(copy.managed).toBeNull();
      expect(copy.view).toBeNull();
    });
  });

  it("opens the profile in use, which a switch can make another than the default", () => {
    const manager = { enteredHere: true, profileName: "Weekend" } as const;

    expect(
      missingTherapySettingCopy(MissingTherapySetting.CarbRatio, OWNER, manager).fix?.href
    ).toBe("/settings/profile?name=Weekend");
  });

  it.each(SETTINGS)("names %s the same for every reader", (setting) => {
    const { label, forecastOff } = missingTherapySettingCopy(setting, OWNER, HERE);

    expect(missingTherapySettingCopy(setting, undefined, HERE)).toMatchObject({
      label,
      forecastOff,
    });
  });

  it.each([
    [MissingTherapySetting.InsulinActionTime, "/setup/devices"],
    [MissingTherapySetting.CarbRatio, "/settings/profile"],
    [MissingTherapySetting.AbsorptionRate, "/settings/patient#carb-absorption-rate"],
    [MissingTherapySetting.Sensitivity, "/settings/profile"],
    [MissingTherapySetting.BasalSchedule, "/settings/profile"],
    [MissingTherapySetting.Targets, "/settings/profile"],
  ])("sends an owner who misses %s to %s", (setting, href) => {
    expect(missingTherapySettingCopy(setting, OWNER, HERE).fix?.href).toBe(href);
  });

  it("sends a therapy writer without full access to the patient record for the insulin", () => {
    expect(
      missingTherapySettingCopy(MissingTherapySetting.InsulinActionTime, THERAPY_WRITER, HERE).fix
    ).toEqual({
      help: "Set a rapid-acting insulin and its action time in the patient record.",
      href: "/settings/patient",
    });
  });

  it.each(SETTINGS.filter((s) => s !== MissingTherapySetting.InsulinActionTime))(
    "tells a therapy writer the same as an owner about %s",
    (setting) => {
      const { fix } = missingTherapySettingCopy(setting, THERAPY_WRITER, HERE);

      expect(fix).not.toBeNull();
      expect(fix).toEqual(missingTherapySettingCopy(setting, OWNER, HERE).fix);
    }
  );
});

describe("missingTherapySettingCopy for a profile that another app manages", () => {
  it("splits the settings into those only the profile holds and the others", () => {
    expect(SETTINGS.filter(isProfileSetting).sort()).toEqual([...PROFILE_SETTINGS].sort());
    expect(SETTINGS.filter((s) => !isProfileSetting(s)).sort()).toEqual([...OTHER_SETTINGS].sort());
  });

  const SENT: [MissingTherapySetting, string][] = [
    [MissingTherapySetting.CarbRatio, "a carb ratio"],
    [MissingTherapySetting.Sensitivity, "an insulin sensitivity"],
    [MissingTherapySetting.BasalSchedule, "basal rates"],
    [MissingTherapySetting.Targets, "a target range"],
  ];

  it.each(SENT)(
    "says that the app did not send %s, and where a writer sets it",
    (setting, what) => {
      expect(missingTherapySettingCopy(setting, OWNER, GLOOKO)).toMatchObject({
        fix: null,
        managed: `Glooko manages this profile and did not send ${what}.`,
        view: {
          text: "Set the value in Glooko, or copy the profile to set it in Nocturne.",
          href: "/settings/profile?name=Work%20days",
        },
      });
    }
  );

  it.each(SENT)("does not invent a name when the app is unknown: %s", (setting, what) => {
    expect(missingTherapySettingCopy(setting, OWNER, UNNAMED)).toMatchObject({
      fix: null,
      managed: `Another app manages this profile and did not send ${what}.`,
      view: {
        text: "Set the value in that app, or copy the profile to set it in Nocturne.",
        href: "/settings/profile",
      },
    });
  });

  it.each(SENT)("sends a writer to copy an imported profile without %s", (setting, what) => {
    expect(missingTherapySettingCopy(setting, OWNER, IMPORTED)).toMatchObject({
      fix: null,
      managed: `This profile was imported without ${what}.`,
      view: {
        text: "Copy the profile to set the value in Nocturne.",
        href: "/settings/profile?name=Default",
      },
    });
  });

  it.each(PROFILE_SETTINGS)("sends an owner with no profile to enter one: %s", (setting) => {
    expect(missingTherapySettingCopy(setting, OWNER, "nobody")).toMatchObject({
      fix: { help: "Enter a therapy profile.", href: "/setup/therapy" },
      managed: null,
      view: null,
    });
    expect(missingTherapySettingCopy(setting, THERAPY_WRITER, "nobody")).toMatchObject({
      fix: null,
      managed: null,
      view: null,
    });
  });

  it.each(PROFILE_SETTINGS)("says the same about %s to a reader who cannot set it", (setting) => {
    expect(missingTherapySettingCopy(setting, VIEWER, GLOOKO)).toMatchObject({
      fix: null,
      managed: missingTherapySettingCopy(setting, OWNER, GLOOKO).managed,
      view: null,
    });
  });

  it.each(PROFILE_SETTINGS)("only links to the profile for %s, manager unknown", (setting) => {
    expect(missingTherapySettingCopy(setting, THERAPY_WRITER, undefined)).toMatchObject({
      fix: null,
      managed: null,
      view: { text: "View the therapy profile.", href: "/settings/profile" },
    });
    expect(missingTherapySettingCopy(setting, VIEWER, undefined)).toMatchObject({
      fix: null,
      managed: null,
      view: null,
    });
  });

  it.each(OTHER_SETTINGS)("still says where to set %s, held outside the profile", (setting) => {
    const here = missingTherapySettingCopy(setting, OWNER, HERE);

    expect(here.fix).not.toBeNull();
    expect(missingTherapySettingCopy(setting, OWNER, GLOOKO)).toEqual(here);
    expect(missingTherapySettingCopy(setting, OWNER, undefined)).toEqual(here);
  });
});

describe("the texts wuchale extracts", () => {
  const file = parseTypeScript(
    "missing-therapy-setting.svelte.ts",
    readFileSync(new URL("./missing-therapy-setting.svelte.ts", import.meta.url), "utf8")
  );
  const extracted = new Set<string>();
  forEachCodeNode([{ node: file, file, origin: 0 }], (node) => {
    if (ts.isStringLiteral(node) || ts.isNoSubstitutionTemplateLiteral(node)) {
      if (extractable(node.text, false)) extracted.add(node.text);
    } else if (ts.isTemplateExpression(node)) {
      const text =
        node.head.text + node.templateSpans.map((span) => `{0}${span.literal.text}`).join("");
      if (extractable(text, node.head.text === "")) extracted.add(text);
    }
  });

  it.each(SETTINGS)("hold every sentence about %s whole", (setting) => {
    const cases = [
      missingTherapySettingCopy(setting, OWNER, HERE),
      missingTherapySettingCopy(setting, THERAPY_WRITER, HERE),
      missingTherapySettingCopy(setting, OWNER, { app: "{0}", imported: false, profileName: null }),
      missingTherapySettingCopy(setting, OWNER, UNNAMED),
      missingTherapySettingCopy(setting, OWNER, IMPORTED),
      missingTherapySettingCopy(setting, OWNER, "nobody"),
      missingTherapySettingCopy(setting, OWNER, undefined),
    ];
    const shown = cases.flatMap(({ label, forecastOff, fix, managed, view }) => [
      label,
      forecastOff,
      ...(fix ? [fix.help] : []),
      ...(managed ? [managed] : []),
      ...(view ? [view.text] : []),
    ]);

    expect(shown.filter((text) => !extracted.has(text))).toEqual([]);
  });
});

describe("the lists of missing settings", () => {
  const settings = [MissingTherapySetting.InsulinActionTime, MissingTherapySetting.CarbRatio];

  it("joins the labels on one line", () => {
    expect(missingSettingLabels(settings)).toBe("No insulin action time; No carb ratio");
  });

  it("gives a pill the instruction only for a reader who can follow it", () => {
    expect(missingSettingInfo(settings, OWNER, HERE)).toEqual([
      {
        label: "No insulin action time",
        value: "Set a rapid-acting insulin and its action time in Devices.",
      },
      { label: "No carb ratio", value: "Set a carb ratio in the therapy profile." },
    ]);
    expect(missingSettingInfo(settings, ["therapy.read"], HERE)).toEqual([
      { label: "No insulin action time", value: "" },
      { label: "No carb ratio", value: "" },
    ]);
  });

  it("tells a pill which app did not send a value", () => {
    expect(missingSettingInfo(settings, OWNER, GLOOKO)).toEqual([
      {
        label: "No insulin action time",
        value: "Set a rapid-acting insulin and its action time in Devices.",
      },
      {
        label: "No carb ratio",
        value:
          "Glooko manages this profile and did not send a carb ratio. Set the value in Glooko, or copy the profile to set it in Nocturne.",
        href: "/settings/profile?name=Work%20days",
      },
    ]);
  });

  it("gives a pill the link to the profile while the manager is unknown", () => {
    expect(missingSettingInfo([MissingTherapySetting.CarbRatio], OWNER, undefined)).toEqual([
      { label: "No carb ratio", value: "View the therapy profile.", href: "/settings/profile" },
    ]);
  });
});
