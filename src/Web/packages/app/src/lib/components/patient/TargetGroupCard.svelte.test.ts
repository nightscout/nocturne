import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { page as pageState } from "$app/state";
import { DiabetesPopulation, type TargetGroupState } from "@nocturne/api-client";

let group: DiabetesPopulation;
let set_args: unknown[];
let range_writes: unknown[];
let set_impl: () => Promise<unknown>;
let therapy_settings: { id: string; profileName: string; isDefault?: boolean }[];
let uploaded: string[];
let default_profile_name: string | undefined;
let summary_error: Error | undefined;

const choices: TargetGroupState["choices"] = [
  {
    group: DiabetesPopulation.Type1Adult,
    targets: { targetLow: 70, targetHigh: 180, targetTIR: 70, maxTBR: 4 },
  },
  {
    group: DiabetesPopulation.Elderly,
    targets: { targetLow: 70, targetHigh: 180, targetTIR: 50, maxTBR: 1 },
  },
  {
    group: DiabetesPopulation.PregnancyType1,
    targets: { targetLow: 63, targetHigh: 140, targetTIR: 70, maxTBR: 4 },
  },
  {
    group: DiabetesPopulation.Pregnancy,
    targets: { targetLow: 63, targetHigh: 140 },
  },
];

vi.mock("#lib/api/generated/patientRecords.generated.remote.js", async () => {
  const { remoteCommand, remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return {
    getTargetGroup: () =>
      remoteQuery((): TargetGroupState => ({
        group,
        default: DiabetesPopulation.Type1Adult,
        choices,
      })),
    setTargetGroup: remoteCommand((arg) => {
      const args = arg as { group: DiabetesPopulation };
      set_args.push(args);
      return set_impl().then((result) => {
        group = args.group;
        return result;
      });
    }),
  };
});
vi.mock("#lib/api/generated/profiles.generated.remote.js", async () => {
  const { remoteCommand, remoteQuery, remoteQueryError } =
    await import("#lib/test-stubs/remote-resource.js");
  return {
    getProfileSummary: () =>
      summary_error
        ? remoteQueryError(summary_error)
        : remoteQuery(() => ({
            therapySettings: therapy_settings,
            origins: therapy_settings.map(({ profileName }) => ({
              profileName,
              displayName: `${profileName} (shown)`,
              isEditable: !uploaded.includes(profileName),
            })),
            defaultProfileName: default_profile_name,
          })),
    editProfile: remoteCommand((args) => {
      range_writes.push(args);
      return Promise.resolve({});
    }),
  };
});

import TargetGroupCard from "./TargetGroupCard.svelte";

async function renderCard() {
  return render(TargetGroupCard);
}

const suggestion = () => page.getByTestId("target-group-suggestion");

describe("TargetGroupCard", () => {
  beforeEach(() => {
    pageState.data = { effectivePermissions: ["therapy.readwrite"] };
    group = DiabetesPopulation.Type1Adult;
    set_args = [];
    range_writes = [];
    set_impl = () => Promise.resolve({});
    therapy_settings = [
      { id: "d1", profileName: "Default" },
      { id: "w1", profileName: "Weekend" },
    ];
    uploaded = [];
    default_profile_name = "Weekend";
    summary_error = undefined;
  });

  it("offers the groups the API gives, marks the one in force and states each group's goals", async () => {
    await renderCard();

    for (const name of [
      "Type 1 or type 2, adult",
      "Older or high risk",
      "Pregnancy, type 1",
      "Pregnancy, type 2 or gestational",
    ])
      await expect.element(page.getByRole("radio", { name: new RegExp(name) })).toBeVisible();
    await expect
      .element(page.getByRole("radio", { name: /Type 1 or type 2, adult/ }))
      .toBeChecked();
    await expect
      .element(page.getByTestId(`target-group-${DiabetesPopulation.Elderly}`))
      .toMatchTextContent(/more than 50% of the time in range, less than 1% below it/);
    await expect
      .element(page.getByTestId(`target-group-${DiabetesPopulation.Pregnancy}`))
      .toMatchTextContent(/No goal for the time in range/);
  });

  it("makes no offer on load, whatever group is in force", async () => {
    group = DiabetesPopulation.PregnancyType1;
    await renderCard();

    await expect.element(page.getByRole("radio", { name: /Pregnancy, type 1/ })).toBeChecked();
    expect(suggestion().elements()).toHaveLength(0);
  });

  it("after a pick offers the group's consensus range and writes it to the default profile only on the click", async () => {
    await renderCard();

    await page.getByRole("radio", { name: /Pregnancy, type 1/ }).click();

    await expect.poll(() => set_args).toEqual([{ group: DiabetesPopulation.PregnancyType1 }]);
    await expect.element(suggestion()).toBeVisible();
    await expect.element(suggestion()).toMatchTextContent(/63/);
    await expect.element(suggestion()).toMatchTextContent(/default profile, “Weekend \(shown\)”/);
    expect(range_writes).toEqual([]);

    await page.getByRole("button", { name: "Use the consensus range" }).click();

    await expect
      .poll(() => range_writes)
      .toEqual([
        {
          profileName: "Weekend",
          versionId: "w1",
          glucoseUnits: "mg/dl",
          targetRange: [{ time: "00:00", low: 63, high: 140 }],
        },
      ]);
    await expect.poll(() => suggestion().elements().length).toBe(0);
  });

  it("says why the range cannot change when the default profile was not entered here", async () => {
    uploaded = ["Weekend"];
    await renderCard();

    await page.getByRole("radio", { name: /Pregnancy, type 1/ }).click();

    await expect
      .element(page.getByRole("button", { name: "Use the consensus range" }))
      .toBeDisabled();
    await expect.element(page.getByText(/was not entered in Nocturne/)).toBeVisible();
  });

  it("offers no write when there is no profile to write to", async () => {
    therapy_settings = [];
    default_profile_name = undefined;
    await renderCard();

    await page.getByRole("radio", { name: /Pregnancy, type 1/ }).click();

    await expect.element(suggestion()).toMatchTextContent(/63/);
    await expect.element(page.getByText(/You have no profile/)).toBeVisible();
    expect(page.getByRole("button", { name: "Use the consensus range" }).elements()).toHaveLength(
      0
    );
  });

  it.each([
    ["the server names no default profile", () => (default_profile_name = undefined)],
    ["the named profile is not in the list", () => (default_profile_name = "Night")],
    ["the name differs in case", () => (default_profile_name = "weekend")],
    ["the profiles do not load", () => (summary_error = new Error("down"))],
  ])("offers no write and says why when %s", async (_, arrange) => {
    therapy_settings = [
      { id: "d1", profileName: "Default" },
      { id: "w1", profileName: "Weekend", isDefault: true },
    ];
    arrange();
    await renderCard();

    await page.getByRole("radio", { name: /Pregnancy, type 1/ }).click();

    await expect.element(page.getByText(/We could not find your default profile/)).toBeVisible();
    expect(page.getByRole("button", { name: "Use the consensus range" }).elements()).toHaveLength(
      0
    );
    expect(range_writes).toEqual([]);
  });

  it("states a failed save and makes no offer", async () => {
    set_impl = () => Promise.reject(new Error("no"));
    await renderCard();

    await page.getByRole("radio", { name: /Older or high risk/ }).click();

    await expect.element(page.getByText("We could not save the target group.")).toBeVisible();
    expect(suggestion().elements()).toHaveLength(0);
  });

  it("says that it cannot change, where the page does not, to a reader only", async () => {
    const view = await render(TargetGroupCard, { explainReadOnly: true });
    await expect.element(page.getByRole("radiogroup")).toBeVisible();
    expect(page.getByTestId("cannot-change-note").elements()).toHaveLength(0);
    await view.unmount();

    pageState.data = { effectivePermissions: ["therapy.read"] };
    await render(TargetGroupCard, { explainReadOnly: true });
    await expect.element(page.getByText("You can see this card but not change it.")).toBeVisible();
  });

  it("shows a reader with therapy.read the group in force and offers no choice", async () => {
    pageState.data = { effectivePermissions: ["therapy.read"] };
    group = DiabetesPopulation.Elderly;
    await renderCard();

    await expect
      .element(page.getByTestId("target-group-in-force"))
      .toMatchTextContent(/Older or high risk.*more than 50% of the time in range/);
    expect(page.getByRole("radio").elements()).toHaveLength(0);
    expect(page.getByRole("button").elements()).toHaveLength(0);
  });
});
