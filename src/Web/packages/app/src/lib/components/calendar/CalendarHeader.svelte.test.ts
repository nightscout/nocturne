import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, vi } from "vitest";
import CalendarHeader from "./CalendarHeader.svelte";

const MONTH_NAMES = [
  "January",
  "February",
  "March",
  "April",
  "May",
  "June",
  "July",
  "August",
  "September",
  "October",
  "November",
  "December",
];

describe("CalendarHeader", () => {
  it("renders the Calendar title", async () => {
    await render(CalendarHeader, {
      viewDate: new Date(2025, 5, 15), // June 2025
      viewMode: "tir",
      isCurrentMonth: true,
      MONTH_NAMES,
      previousMonth: () => {},
      nextMonth: () => {},
      goToToday: () => {},
      setViewMode: () => {},
      showTirPercent: false,
      setShowTirPercent: () => {},
    });

    await expect.element(page.getByText("Calendar")).toBeVisible();
  });

  it("shows the current month and year", async () => {
    await render(CalendarHeader, {
      viewDate: new Date(2025, 5, 15), // June
      viewMode: "tir",
      isCurrentMonth: true,
      MONTH_NAMES,
      previousMonth: () => {},
      nextMonth: () => {},
      goToToday: () => {},
      setViewMode: () => {},
      showTirPercent: false,
      setShowTirPercent: () => {},
    });

    await expect.element(page.getByText(/June/)).toBeVisible();
    await expect.element(page.getByText(/2025/)).toBeVisible();
  });

  it("hides Today button when viewing current month", async () => {
    await render(CalendarHeader, {
      viewDate: new Date(),
      viewMode: "tir",
      isCurrentMonth: true,
      MONTH_NAMES,
      previousMonth: () => {},
      nextMonth: () => {},
      goToToday: () => {},
      setViewMode: () => {},
      showTirPercent: false,
      setShowTirPercent: () => {},
    });

    await expect.element(page.getByRole("button", { name: "Today" })).not.toBeInTheDocument();
  });

  it("shows Today button when not viewing current month", async () => {
    await render(CalendarHeader, {
      viewDate: new Date(2024, 0, 1),
      viewMode: "tir",
      isCurrentMonth: false,
      MONTH_NAMES,
      previousMonth: () => {},
      nextMonth: () => {},
      goToToday: () => {},
      setViewMode: () => {},
      showTirPercent: false,
      setShowTirPercent: () => {},
    });

    await expect.element(page.getByRole("button", { name: "Today" })).toBeVisible();
  });

  it("calls previousMonth when left arrow clicked", async () => {
    const prev = vi.fn();

    await render(CalendarHeader, {
      viewDate: new Date(2025, 5, 15),
      viewMode: "tir",
      isCurrentMonth: false,
      MONTH_NAMES,
      previousMonth: prev,
      nextMonth: () => {},
      goToToday: () => {},
      setViewMode: () => {},
      showTirPercent: false,
      setShowTirPercent: () => {},
    });

    // Click the first icon button (left arrow)
    const buttons = page.getByRole("button");
    await buttons.first().click();
    expect(prev).toHaveBeenCalled();
  });

  it("renders TIR and Profile toggle options", async () => {
    await render(CalendarHeader, {
      viewDate: new Date(2025, 5, 15),
      viewMode: "tir",
      isCurrentMonth: true,
      MONTH_NAMES,
      previousMonth: () => {},
      nextMonth: () => {},
      goToToday: () => {},
      setViewMode: () => {},
      showTirPercent: false,
      setShowTirPercent: () => {},
    });

    await expect.element(page.getByText("TIR", { exact: true })).toBeVisible();
    await expect.element(page.getByText("Profile")).toBeVisible();
  });

  it("renders glucose color legend", async () => {
    await render(CalendarHeader, {
      viewDate: new Date(2025, 5, 15),
      viewMode: "tir",
      isCurrentMonth: true,
      MONTH_NAMES,
      previousMonth: () => {},
      nextMonth: () => {},
      goToToday: () => {},
      setViewMode: () => {},
      showTirPercent: false,
      setShowTirPercent: () => {},
    });

    for (const label of ["Very high", "High", "In range", "Low", "Very low"]) {
      await expect.element(page.getByText(label, { exact: true })).toBeVisible();
    }
  });

  // The header is its own @container: the explanation needs @2xl (42rem) and the
  // click hint @xl (36rem), both wider than the runner's default 414px viewport.
  async function atWidth(width: number, body: () => Promise<void>) {
    const original = [window.innerWidth, window.innerHeight] as const;
    await page.viewport(width, 800);
    try {
      await body();
    } finally {
      await page.viewport(original[0], original[1]);
    }
  }

  it("shows profile mode explanation when in profile view", async () => {
    await atWidth(1024, async () => {
      await render(CalendarHeader, {
        viewDate: new Date(2025, 5, 15),
        viewMode: "profile",
        isCurrentMonth: true,
        MONTH_NAMES,
        previousMonth: () => {},
        nextMonth: () => {},
        goToToday: () => {},
        setViewMode: () => {},
        showTirPercent: false,
        setShowTirPercent: () => {},
      });

      await expect.element(page.getByText("Daily glucose profile")).toBeVisible();
      await expect.element(page.getByText("Green band = target range")).toBeVisible();
    });
  });

  it("shows click instruction", async () => {
    await atWidth(1024, async () => {
      await render(CalendarHeader, {
        viewDate: new Date(2025, 5, 15),
        viewMode: "tir",
        isCurrentMonth: true,
        MONTH_NAMES,
        previousMonth: () => {},
        nextMonth: () => {},
        goToToday: () => {},
        setViewMode: () => {},
        showTirPercent: false,
        setShowTirPercent: () => {},
      });

      await expect.element(page.getByText("Select any day to view detailed report")).toBeVisible();
    });
  });

  it("hides the explanation and click instruction on a narrow header", async () => {
    await atWidth(390, async () => {
      await render(CalendarHeader, {
        viewDate: new Date(2025, 5, 15),
        viewMode: "profile",
        isCurrentMonth: true,
        MONTH_NAMES,
        previousMonth: () => {},
        nextMonth: () => {},
        goToToday: () => {},
        setViewMode: () => {},
        showTirPercent: false,
        setShowTirPercent: () => {},
      });

      await expect.element(page.getByText("Calendar")).toBeVisible();
      await expect.element(page.getByText("Daily glucose profile")).not.toBeVisible();
      await expect
        .element(page.getByText("Select any day to view detailed report"))
        .not.toBeVisible();
    });
  });
  describe("Show TIR % toggle", () => {
    const base = {
      viewDate: new Date(2025, 5, 15),
      isCurrentMonth: true,
      MONTH_NAMES,
      previousMonth: () => {},
      nextMonth: () => {},
      goToToday: () => {},
      setViewMode: () => {},
    };

    it("is off when the preference is off", async () => {
      await render(CalendarHeader, {
        ...base,
        viewMode: "tir",
        showTirPercent: false,
        setShowTirPercent: () => {},
      });

      await expect.element(page.getByRole("switch", { name: "Show TIR %" })).not.toBeChecked();
    });

    it("reflects an enabled preference", async () => {
      await render(CalendarHeader, {
        ...base,
        viewMode: "tir",
        showTirPercent: true,
        setShowTirPercent: () => {},
      });

      await expect.element(page.getByRole("switch", { name: "Show TIR %" })).toBeChecked();
    });

    it("reports the new value when clicked", async () => {
      const setShowTirPercent = vi.fn();
      await render(CalendarHeader, {
        ...base,
        viewMode: "tir",
        showTirPercent: false,
        setShowTirPercent,
      });

      await page.getByRole("switch", { name: "Show TIR %" }).click();

      expect(setShowTirPercent).toHaveBeenCalledWith(true);
    });

    it("is absent from the profile view, which has no bar to label", async () => {
      await render(CalendarHeader, {
        ...base,
        viewMode: "profile",
        showTirPercent: true,
        setShowTirPercent: () => {},
      });

      await expect
        .element(page.getByRole("switch", { name: "Show TIR %" }))
        .not.toBeInTheDocument();
    });
  });
});
