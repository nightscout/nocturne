import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it, vi } from "vitest";

import Finish, { type ImportResult, type SourceResult } from "./Finish.svelte";
import { PatientRelationship } from "#lib/api/index.js";
import { patientVoice, type PatientVoice } from "#lib/onboarding/patient-voice.svelte.js";
import { words } from "#lib/test-utils/words.js";

const noop = () => {};

async function renderFinish(
  path: "fresh" | "migration",
  {
    source = null,
    importResult = null,
    voice = patientVoice({ relationship: PatientRelationship.Self }),
  }: { source?: SourceResult; importResult?: ImportResult; voice?: PatientVoice } = {}
) {
  return render(Finish, {
    path,
    source,
    importResult,
    voice,
    onContinue: noop,
    onTakeTour: noop,
  });
}

describe("Finish", () => {
  it("does not claim a data source when none was connected", async () => {
    await renderFinish("fresh");

    await expect.element(page.getByText(/have not connected a data source yet/)).toBeVisible();
    await expect.element(page.getByText(/CGM is connected/)).not.toBeInTheDocument();
    await expect.element(page.getByText(/target range/)).not.toBeInTheDocument();
  });

  it("says a saved connector has yet to sync", async () => {
    await renderFinish("fresh", { source: "connector-saved" });

    await expect.element(page.getByText(words("after its first sync"))).toBeVisible();
  });

  it("says an uploader is sending only once it is", async () => {
    await renderFinish("fresh", { source: "uploader-receiving" });

    await expect.element(page.getByText(/is sending readings to Nocturne/)).toBeVisible();
  });

  it.each([
    [null, words("has not been imported yet")],
    ["failed", words("some or all of the history is missing")],
    ["running", words("may still be running")],
    ["partial", words("not all of it")],
    ["nothing", words("Nothing was copied from Nightscout.")],
    ["complete", words("now has a copy of")],
  ] as const)("describes a %s import as it ended", async (importResult, lead) => {
    await renderFinish("migration", { importResult });

    await expect.element(page.getByText(lead)).toBeVisible();
  });

  it("welcomes the data home only after a complete import", async () => {
    await renderFinish("migration", { importResult: "partial" });

    await expect.element(page.getByRole("heading", { name: /You are in/ })).toBeVisible();
    await expect.element(page.getByText(/is home/)).not.toBeInTheDocument();
  });

  it.each([
    [PatientRelationship.Self, "Your data is home.", /your uploaders keep\s+sending/],
    [PatientRelationship.Caregiver, "Sam's data is home.", /Sam's uploaders keep\s+sending/],
    [undefined, "The data is home.", /its uploaders keep\s+sending/],
  ])("words a complete import for %s", async (relationship, heading, body) => {
    await renderFinish("migration", {
      importResult: "complete",
      voice: patientVoice({ relationship, patientName: "Sam" }),
    });

    await expect.element(page.getByRole("heading", { name: heading })).toBeVisible();
    await expect.element(page.getByText(body)).toBeVisible();
  });

  it("says where the plan can be seen again, to a person who has one", async () => {
    const plan = page.getByText("To see your plan here again, open the link from the guide.");
    const props = {
      path: "fresh" as const,
      source: null,
      importResult: null,
      voice: patientVoice(null),
      onContinue: noop,
      onTakeTour: noop,
    };
    const view = await render(Finish, { ...props, hasPlan: true });
    await expect.element(plan).toBeVisible();
    await view.unmount();

    await render(Finish, props);
    await expect.element(plan).not.toBeInTheDocument();
  });

  it("ends the core by continuing to the setup hub", async () => {
    const onContinue = vi.fn();
    await render(Finish, {
      path: "fresh",
      source: null,
      importResult: null,
      voice: patientVoice(null),
      onContinue,
      onTakeTour: noop,
    });

    await page.getByRole("button", { name: "Continue setting up" }).click();

    expect(onContinue).toHaveBeenCalledOnce();
  });

  it("offers the quick tour and none of the retired setup guides", async () => {
    const onTakeTour = vi.fn();
    await render(Finish, {
      path: "migration",
      source: null,
      importResult: "complete",
      voice: patientVoice(null),
      onContinue: noop,
      onTakeTour,
    });

    await page.getByRole("button", { name: "Take the 60-second tour" }).click();

    expect(onTakeTour).toHaveBeenCalledOnce();
    await expect.element(page.getByText("A few next things")).not.toBeInTheDocument();
    await expect.element(page.getByText("Your first report")).not.toBeInTheDocument();
  });

  it("offers no public share link", async () => {
    await renderFinish("fresh");

    await expect.element(page.getByText(/share link/i)).not.toBeInTheDocument();
    await expect.element(page.getByRole("checkbox")).not.toBeInTheDocument();
  });
});
