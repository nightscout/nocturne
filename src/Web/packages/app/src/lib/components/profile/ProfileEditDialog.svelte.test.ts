import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, vi } from "vitest";
import ProfileEditDialog from "./ProfileEditDialog.svelte";

function makeProfile(over: Record<string, unknown> = {}) {
  return {
    id: "p1",
    defaultProfile: "Weekday",
    units: "mg/dl",
    store: {
      Weekday: {
        units: "mg/dl",
        timezone: "UTC",
        dia: 4,
        carbs_hr: 20,
        basal: [{ time: "00:00", value: 0.8 }],
        carbratio: [{ time: "00:00", value: 10 }],
        sens: [{ time: "00:00", value: 50 }],
        target_low: [{ time: "00:00", value: 90 }],
        target_high: [{ time: "00:00", value: 120 }],
      },
    },
    ...over,
  };
}

async function renderDialog(
  profile: ReturnType<typeof makeProfile> | null,
  storeName: string | null
) {
  await render(ProfileEditDialog, {
    props: { open: true, profile, storeName, onClose: vi.fn(), onSave: vi.fn() },
  });
}

describe("ProfileEditDialog", () => {
  it("titles the dialog with the store being edited", async () => {
    await renderDialog(makeProfile(), "Weekday");

    await expect
      .element(page.getByRole("heading", { name: "Edit profile: Weekday" }))
      .toBeVisible();
    await expect.element(page.getByRole("button", { name: "Save changes" })).toBeVisible();
  });

  it("falls back to the default profile name when no store is named", async () => {
    await renderDialog(makeProfile(), null);

    await expect
      .element(page.getByRole("heading", { name: "Edit profile: Weekday" }))
      .toBeVisible();
  });

  it("says no profile is selected when given none", async () => {
    await renderDialog(null, null);

    await expect
      .element(page.getByRole("heading", { name: "Edit profile: Unknown" }))
      .toBeVisible();
    await expect.element(page.getByText("No profile selected for editing.")).toBeVisible();
  });

  it("warns before editing an externally managed profile", async () => {
    await renderDialog(makeProfile({ isExternallyManaged: true }), "Weekday");

    await expect
      .element(page.getByRole("heading", { name: "Externally managed profile" }))
      .toBeVisible();
    await expect.element(page.getByText(/managed by an external source/)).toBeVisible();

    await page.getByRole("button", { name: "I understand" }).click();
    await expect
      .element(page.getByRole("heading", { name: "Externally managed profile" }))
      .not.toBeInTheDocument();
  });

  it("does not warn for a profile Nocturne manages", async () => {
    await renderDialog(makeProfile(), "Weekday");

    await expect
      .element(page.getByRole("heading", { name: "Edit profile: Weekday" }))
      .toBeVisible();
    await expect
      .element(page.getByRole("heading", { name: "Externally managed profile" }))
      .not.toBeInTheDocument();
  });

  describe("duration of insulin action", () => {
    async function renderForSave(profile: ReturnType<typeof makeProfile>) {
      const onSave = vi.fn();
      await render(ProfileEditDialog, {
        props: {
          open: true,
          profile,
          storeName: "Weekday",
          onClose: vi.fn(),
          onSave,
        },
      });
      return onSave;
    }

    it("shows the profile's own value", async () => {
      await renderForSave(makeProfile());

      await expect
        .element(page.getByLabelText("Duration of insulin action (hours)"))
        .toHaveValue(4);
    });

    it("shows an empty field for a profile with none, and saves none", async () => {
      const profile = makeProfile();
      delete (profile.store.Weekday as { dia?: number }).dia;
      const onSave = await renderForSave(profile);

      await expect
        .element(page.getByLabelText("Duration of insulin action (hours)"))
        .toHaveValue(null);
      await page.getByRole("button", { name: "Save changes" }).click();

      expect(onSave.mock.calls[0][0].store.Weekday.dia).toBeUndefined();
    });

    it("saves none once the person empties the field", async () => {
      const onSave = await renderForSave(makeProfile());

      await page.getByLabelText("Duration of insulin action (hours)").fill("");
      await page.getByRole("button", { name: "Save changes" }).click();

      expect(onSave.mock.calls[0][0].store.Weekday.dia).toBeUndefined();
    });

    it("saves the value the person types", async () => {
      const onSave = await renderForSave(makeProfile());

      await page.getByLabelText("Duration of insulin action (hours)").fill("5.5");
      await page.getByRole("button", { name: "Save changes" }).click();

      expect(onSave.mock.calls[0][0].store.Weekday.dia).toBe(5.5);
    });
  });

  describe("carbs absorption rate", () => {
    async function renderForSave(profile: ReturnType<typeof makeProfile>) {
      const onSave = vi.fn();
      await render(ProfileEditDialog, {
        props: {
          open: true,
          profile,
          storeName: "Weekday",
          onClose: vi.fn(),
          onSave,
        },
      });
      return onSave;
    }

    it("shows an empty field for a profile with none, and saves none", async () => {
      const profile = makeProfile();
      delete (profile.store.Weekday as { carbs_hr?: number }).carbs_hr;
      const onSave = await renderForSave(profile);

      await expect.element(page.getByLabelText("Carbs absorption rate (g/hr)")).toHaveValue(null);
      await page.getByRole("button", { name: "Save changes" }).click();

      expect(onSave.mock.calls[0][0].store.Weekday.carbs_hr).toBeUndefined();
    });

    it("saves none once the person empties the field", async () => {
      const onSave = await renderForSave(makeProfile());

      await page.getByLabelText("Carbs absorption rate (g/hr)").fill("");
      await page.getByRole("button", { name: "Save changes" }).click();

      expect(onSave.mock.calls[0][0].store.Weekday.carbs_hr).toBeUndefined();
    });

    it("saves the value the person types", async () => {
      const onSave = await renderForSave(makeProfile());

      await page.getByLabelText("Carbs absorption rate (g/hr)").fill("30");
      await page.getByRole("button", { name: "Save changes" }).click();

      expect(onSave.mock.calls[0][0].store.Weekday.carbs_hr).toBe(30);
    });
  });
});
