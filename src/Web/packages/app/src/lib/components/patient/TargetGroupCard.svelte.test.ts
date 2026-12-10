import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import {
  DiabetesPopulation,
  type TargetGroupState,
} from "@nocturne/api-client";

let group: DiabetesPopulation;
let set_args: unknown[];
let range_writes: unknown[];
let set_impl: () => Promise<unknown>;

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

vi.mock("#lib/api/generated/patientRecords.generated.remote.js", () => ({
  getTargetGroup: () => ({
    get current(): TargetGroupState {
      return { group, default: DiabetesPopulation.Type1Adult, choices };
    },
    loading: false,
    error: undefined,
  }),
  setTargetGroup: (args: { group: DiabetesPopulation }) => {
    set_args.push(args);
    return set_impl().then((result) => {
      group = args.group;
      return result;
    });
  },
}));
vi.mock("#lib/api/generated/profiles.generated.remote.js", () => ({
  createTargetRangeSchedule: (args: unknown) => {
    range_writes.push(args);
    return Promise.resolve({});
  },
}));

import TargetGroupCard from "./TargetGroupCard.svelte";

function renderCard(readOnly = false) {
  return render(TargetGroupCard, {
    props: { profileName: "Weekend", readOnly },
  });
}

const suggestion = () => page.getByTestId("target-group-suggestion");

describe("TargetGroupCard", () => {
  beforeEach(() => {
    group = DiabetesPopulation.Type1Adult;
    set_args = [];
    range_writes = [];
    set_impl = () => Promise.resolve({});
  });

  it("offers the groups the API gives, marks the one in force and states each group's goals", async () => {
    renderCard();

    for (const name of [
      "Type 1 or type 2, adult",
      "Older or high risk",
      "Pregnancy, type 1",
      "Pregnancy, type 2 or gestational",
    ])
      await expect
        .element(page.getByRole("radio", { name: new RegExp(name) }))
        .toBeVisible();
    await expect
      .element(page.getByRole("radio", { name: /Type 1 or type 2, adult/ }))
      .toBeChecked();
    await expect
      .element(page.getByTestId(`target-group-${DiabetesPopulation.Elderly}`))
      .toHaveTextContent(
        /more than 50% of the time in range, less than 1% below it/
      );
    await expect
      .element(page.getByTestId(`target-group-${DiabetesPopulation.Pregnancy}`))
      .toHaveTextContent(/No goal for the time in range/);
  });

  it("makes no offer on load, whatever group is in force", async () => {
    group = DiabetesPopulation.PregnancyType1;
    renderCard();

    await expect
      .element(page.getByRole("radio", { name: /Pregnancy, type 1/ }))
      .toBeChecked();
    expect(suggestion().elements()).toHaveLength(0);
  });

  it("after a pick offers the group's consensus range and writes it to the page's profile only on the click", async () => {
    renderCard();

    await page.getByRole("radio", { name: /Pregnancy, type 1/ }).click();

    await expect
      .poll(() => set_args)
      .toEqual([{ group: DiabetesPopulation.PregnancyType1 }]);
    await expect.element(suggestion()).toBeVisible();
    await expect.element(suggestion()).toHaveTextContent(/63/);
    expect(range_writes).toEqual([]);

    await page.getByRole("button", { name: "Use the consensus range" }).click();

    await expect
      .poll(() => range_writes)
      .toEqual([
        expect.objectContaining({
          profileName: "Weekend",
          dataSource: "manual",
          entries: [{ time: "00:00", low: 63, high: 140 }],
        }),
      ]);
    await expect.poll(() => suggestion().elements().length).toBe(0);
  });

  it("says why the range cannot change when another app manages the profile", async () => {
    renderCard(true);

    await page.getByRole("radio", { name: /Pregnancy, type 1/ }).click();

    await expect
      .element(page.getByRole("button", { name: "Use the consensus range" }))
      .toBeDisabled();
    await expect
      .element(page.getByText(/Another app manages this profile/))
      .toBeVisible();
  });

  it("states a failed save and makes no offer", async () => {
    set_impl = () => Promise.reject(new Error("no"));
    renderCard();

    await page.getByRole("radio", { name: /Older or high risk/ }).click();

    await expect
      .element(page.getByText("We could not save the target group."))
      .toBeVisible();
    expect(suggestion().elements()).toHaveLength(0);
  });
});
