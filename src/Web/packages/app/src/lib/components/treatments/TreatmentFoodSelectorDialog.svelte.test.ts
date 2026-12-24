import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, vi, beforeEach } from "vitest";

let favoriteFoods: unknown[] = [];
let recentFoods: unknown[] = [];
let allFoods: unknown[] = [];

const { addFavorite, createFood, toastError } = vi.hoisted(() => ({
  addFavorite: vi.fn(),
  createFood: vi.fn(),
  toastError: vi.fn(),
}));
vi.mock("svelte-sonner", () => ({ toast: { error: toastError, success: vi.fn() } }));

vi.mock("#lib/api/generated/foods.generated.remote.js", () => ({
  getFoods: () => remoteQuery(() => allFoods),
  getFavorites: () => remoteQuery(() => favoriteFoods),
  getRecentFoods: () => remoteQuery(() => recentFoods),
  createFood,
  updateFood: vi.fn(),
  addFavorite,
  removeFavorite: vi.fn(),
}));

import { CarbIntakeFoodInputMode } from "#lib/api/index.js";
import TreatmentFoodSelectorDialog from "./TreatmentFoodSelectorDialog.svelte";

const toast = { _id: "f1", type: "food", name: "Toast", carbs: 15, portion: 1, unit: "slice" };

async function renderDialog(onSubmit = vi.fn()) {
  await render(TreatmentFoodSelectorDialog, {
    props: { open: true, onOpenChange: vi.fn(), onSubmit, totalCarbs: 60, unspecifiedCarbs: 30 },
  });
  return onSubmit;
}

describe("TreatmentFoodSelectorDialog", () => {
  beforeEach(() => {
    favoriteFoods = [];
    recentFoods = [];
    allFoods = [];
    addFavorite.mockReset();
    toastError.mockReset();
  });

  it("opens with nothing selected and the add button disabled", async () => {
    await renderDialog();

    await expect.element(page.getByRole("heading", { name: "Add food" })).toBeVisible();
    await expect.element(page.getByRole("button", { name: "Add food" })).toBeDisabled();
  });

  it("adds a recent food by one portion", async () => {
    recentFoods = [toast];
    allFoods = [toast];
    const onSubmit = await renderDialog();

    await page.getByRole("option", { name: /Toast/ }).click();

    const add = page.getByRole("button", { name: "Add food" });
    await expect.element(add).toBeEnabled();
    await add.click();

    expect(onSubmit).toHaveBeenCalledTimes(1);
    expect(onSubmit.mock.calls[0][0]).toMatchObject({ foodId: "f1", portions: 1 });
    expect(onSubmit.mock.calls[0][1]).toBe("Toast");
  });

  it("adds under one id until it opens again, so that an add sent twice is one entry", async () => {
    recentFoods = [toast];
    allFoods = [toast];
    const onSubmit = vi.fn();
    const props = { open: true, onOpenChange: vi.fn(), onSubmit };
    const { rerender } = await render(TreatmentFoodSelectorDialog, { props });
    const add = async () => {
      await page.getByRole("option", { name: /Toast/ }).click();
      await page.getByRole("button", { name: "Add food" }).click();
    };
    await add();
    await page.getByRole("button", { name: "Add food" }).click();

    await rerender({ open: false });
    await expect.element(page.getByRole("dialog")).not.toBeInTheDocument();
    await rerender({ open: true });
    await add();

    const [first, second, reopened] = onSubmit.mock.calls.map(([request]) => request.recordId);
    expect(first).toMatch(/^[0-9a-f-]{36}$/);
    expect(second).toBe(first);
    expect(reopened).not.toBe(first);
    expect(onSubmit.mock.calls.map(([request]) => request.isRepeat)).toEqual([false, true, false]);
  });

  it("logs carbs without saving a food, with the search text as the note", async () => {
    const onSubmit = await renderDialog();

    await page.getByPlaceholder("Search foods...").fill("Birthday cake");
    await page.getByRole("option", { name: "Log without saving food" }).click();

    await expect.element(page.getByText(/Log carbs without creating a food entry/)).toBeVisible();
    const log = page.getByRole("button", { name: "Log carbs" });
    await expect.element(log).toBeDisabled();

    await page.getByLabelText("Carbs (g)").fill("40");
    await expect.element(log).toBeEnabled();
    await log.click();

    expect(onSubmit).toHaveBeenCalledTimes(1);
    expect(onSubmit.mock.calls[0][0]).toMatchObject({
      recordId: expect.any(String),
      foodId: undefined,
      carbs: 40,
      note: "Birthday cake",
    });
    expect(onSubmit.mock.calls[0][1]).toBe("Birthday cake");
  });

  describe("how much was eaten", () => {
    const portions = page.getByLabelText("Portions");
    const carbs = page.getByLabelText("Carbs (g)");
    const offset = page.getByLabelText("Time offset (min)");
    const scale = page.getByRole("button", { name: "Scale to fill remaining 30g" });
    const sent = { recordId: expect.any(String), isRepeat: false };

    async function chooseToast() {
      recentFoods = [toast];
      allFoods = [toast];
      const onSubmit = await renderDialog();
      await page.getByRole("option", { name: /Toast/ }).click();
      await expect.element(carbs).toHaveValue(15);
      return onSubmit;
    }
    const add = () => page.getByRole("button", { name: "Add food" }).click();

    it("is sent in portions when those were typed last, and the carbs follow them", async () => {
      const onSubmit = await chooseToast();

      await carbs.fill("60");
      await portions.fill("1.5");
      await expect.element(carbs).toHaveValue(22.5);
      await offset.fill("30");
      await add();

      expect(onSubmit.mock.calls).toEqual([
        [
          {
            ...sent,
            foodId: "f1",
            portions: 1.5,
            timeOffsetMinutes: 30,
            inputMode: CarbIntakeFoodInputMode.Portions,
          },
          "Toast",
        ],
      ]);
    });

    it("is sent in carbs when those were typed last, and the portions follow them", async () => {
      const onSubmit = await chooseToast();

      await carbs.fill("12.5");
      await expect.element(portions).toHaveValue(0.83);
      await add();

      expect(onSubmit.mock.calls).toEqual([
        [
          {
            ...sent,
            foodId: "f1",
            carbs: 12.5,
            timeOffsetMinutes: 0,
            inputMode: CarbIntakeFoodInputMode.Carbs,
          },
          "Toast",
        ],
      ]);
    });

    it("fills what is left of the carbs, with and without a food", async () => {
      const onSubmit = await chooseToast();
      await scale.click();
      await expect.element(carbs).toHaveValue(30);
      await expect.element(portions).toHaveValue(2);

      await page.getByPlaceholder("Search foods...").fill("Cake");
      await page.getByRole("option", { name: "Log without saving food" }).click();
      await scale.click();
      await expect.element(carbs).toHaveValue(30);
      await offset.fill("30");
      await page.getByRole("button", { name: "Log carbs" }).click();

      expect(onSubmit.mock.calls).toEqual([
        [
          {
            ...sent,
            carbs: 30,
            timeOffsetMinutes: 30,
            note: "Cake",
            inputMode: CarbIntakeFoodInputMode.Carbs,
          },
          "Cake",
        ],
      ]);
    });

    it("is linked to the food that was created for it", async () => {
      createFood.mockResolvedValueOnce({ ...toast, _id: "f2", name: "Soup" });
      const onSubmit = await renderDialog();

      await page.getByPlaceholder("Search foods...").fill("Soup");
      await page.getByRole("option", { name: 'Create "Soup"' }).click();
      await portions.fill("2");
      await page.getByRole("button", { name: "Save & add" }).click();

      await vi.waitFor(() => expect(onSubmit).toHaveBeenCalledOnce());
      expect(createFood.mock.calls[0][0]).toMatchObject({ name: "Soup" });
      expect(onSubmit.mock.calls[0]).toMatchObject([{ foodId: "f2", portions: 2 }, "Soup"]);
    });
  });

  describe("the favourite star", () => {
    async function selectToast() {
      recentFoods = [toast];
      allFoods = [toast];
      await renderDialog();
      await page.getByRole("option", { name: /Toast/ }).click();
    }

    const star = () => page.getByRole("button", { name: /to favorites$|from favorites$/ });

    it("sends one call for a double click, and disables the star while it runs", async () => {
      let finish: () => void = () => {};
      addFavorite.mockReturnValue(new Promise<void>((resolve) => (finish = resolve)));
      await selectToast();
      await expect.element(star()).toHaveAccessibleName("Add to favorites");

      const button = star().element();
      button.dispatchEvent(new MouseEvent("click", { bubbles: true }));
      button.dispatchEvent(new MouseEvent("click", { bubbles: true }));

      await expect.element(star()).toBeDisabled();
      expect(addFavorite).toHaveBeenCalledTimes(1);

      finish();
      await expect.element(star()).toBeEnabled();
      await expect.element(star()).toHaveAccessibleName("Remove from favorites");
      expect(addFavorite).toHaveBeenCalledTimes(1);
    });

    it("says so once when the call fails", async () => {
      addFavorite.mockRejectedValue(new Error("down"));
      await selectToast();

      await star().click();

      await vi.waitFor(() => expect(toastError).toHaveBeenCalledTimes(1));
      expect(toastError).toHaveBeenCalledWith("Failed to update favorite");
      await expect.element(star()).toHaveAccessibleName("Add to favorites");
      await expect.element(star()).toHaveAttribute("aria-pressed", "false");
    });
  });
});
