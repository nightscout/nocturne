import { describe, expect, it } from "vitest";
import { MissingTherapySetting } from "@nocturne/api-client";
import {
  missingSettingInfo,
  missingSettingLabels,
  missingTherapySettingCopy,
} from "#lib/utils/missing-therapy-setting.svelte.js";

const SETTINGS = Object.values<MissingTherapySetting>(MissingTherapySetting);

const OWNER = ["*"];
const THERAPY_WRITER = ["glucose.read", "therapy.readwrite"];

const CANNOT_SET: [string, readonly string[] | undefined][] = [
  ["a member with read access", ["glucose.read", "treatments.read", "therapy.read"]],
  ["a member who writes other records", ["treatments.readwrite", "devices.readwrite"]],
  ["a share link with one category", ["glucose.read"]],
  ["a reader with no scopes", []],
  ["a reader whose scopes are unknown", undefined],
];

describe("missingTherapySettingCopy", () => {
  describe.each(CANNOT_SET)("for %s", (_reader, granted) => {
    it.each(SETTINGS)("names %s and gives no instruction or link", (setting) => {
      const copy = missingTherapySettingCopy(setting, granted);

      expect(copy.label).toMatch(/^No /);
      expect(copy.phrase).toMatch(/^no /);
      expect(copy.fix).toBeNull();
    });
  });

  it.each(SETTINGS)("names %s the same for every reader", (setting) => {
    const { label, phrase } = missingTherapySettingCopy(setting, OWNER);

    expect(missingTherapySettingCopy(setting, undefined)).toMatchObject({ label, phrase });
  });

  it.each([
    [MissingTherapySetting.InsulinActionTime, "/setup/devices"],
    [MissingTherapySetting.CarbRatio, "/settings/profile"],
    [MissingTherapySetting.AbsorptionRate, "/settings/patient#carb-absorption-rate"],
    [MissingTherapySetting.Sensitivity, "/settings/profile"],
    [MissingTherapySetting.BasalSchedule, "/settings/profile"],
    [MissingTherapySetting.Targets, "/settings/profile"],
  ])("sends an owner who misses %s to %s", (setting, href) => {
    expect(missingTherapySettingCopy(setting, OWNER).fix?.href).toBe(href);
  });

  it("sends a therapy writer without full access to the patient record for the insulin", () => {
    expect(
      missingTherapySettingCopy(MissingTherapySetting.InsulinActionTime, THERAPY_WRITER).fix
    ).toEqual({
      help: "Set a rapid-acting insulin and its action time in the patient record.",
      href: "/settings/patient",
    });
  });

  it.each(SETTINGS.filter((s) => s !== MissingTherapySetting.InsulinActionTime))(
    "tells a therapy writer the same as an owner about %s",
    (setting) => {
      const { fix } = missingTherapySettingCopy(setting, THERAPY_WRITER);

      expect(fix).not.toBeNull();
      expect(fix).toEqual(missingTherapySettingCopy(setting, OWNER).fix);
    }
  );
});

describe("the lists of missing settings", () => {
  const settings = [MissingTherapySetting.InsulinActionTime, MissingTherapySetting.CarbRatio];

  it("joins the labels on one line", () => {
    expect(missingSettingLabels(settings)).toBe("No insulin action time; No carb ratio");
  });

  it("gives a pill the instruction only for a reader who can follow it", () => {
    expect(missingSettingInfo(settings, OWNER)).toEqual([
      {
        label: "No insulin action time",
        value: "Set a rapid-acting insulin and its action time in Devices.",
      },
      { label: "No carb ratio", value: "Set a carb ratio in the therapy profile." },
    ]);
    expect(missingSettingInfo(settings, ["therapy.read"])).toEqual([
      { label: "No insulin action time", value: "" },
      { label: "No carb ratio", value: "" },
    ]);
  });
});
