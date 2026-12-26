import { render } from "vitest-browser-svelte";
import { cdp, page } from "vitest/browser";
import { page as pageState } from "$app/state";
import { afterEach, describe, it, expect, vi, beforeEach } from "vitest";
import {
  pendingQuery,
  remoteForm,
  remoteQuery,
  remoteQueryError,
} from "#lib/test-stubs/remote-resource.js";
import { isBelow, onPhone } from "#lib/test-stubs/touch-device.js";
import { overlayFocused } from "#lib/test-utils/overlay-focus.js";

const { deleteInsulin, updateInsulin, createInsulin } = vi.hoisted(() => ({
  deleteInsulin: vi.fn().mockResolvedValue(undefined),
  updateInsulin: vi.fn(),
  createInsulin: vi.fn(),
}));

let insulinsCurrent: unknown[] = [];
/** Stands in for the read of the insulins when it has no answer. */
let unread: unknown;
let catalogCurrent: unknown[] = [];
let nameMatches: Record<string, unknown> = {};

vi.mock("#lib/api/generated/patientRecords.generated.remote.js", () => ({
  getInsulins: () => unread ?? remoteQuery(() => insulinsCurrent),
  createInsulin: remoteForm((data: unknown) => createInsulin(data)),
  updateInsulin: remoteForm((data: unknown) => updateInsulin(data)),
  deleteInsulin: (...args: unknown[]) => deleteInsulin(...args),
}));

vi.mock("#lib/api/generated/insulinCatalogs.generated.remote.js", () => ({
  getCatalog: () => remoteQuery(() => catalogCurrent),
  getNameMatch: (params: { name: string }) =>
    remoteQuery(() => ({ formulation: nameMatches[params.name] })),
}));

import PatientInsulinManager from "./PatientInsulinManager.svelte";

describe("PatientInsulinManager", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    pageState.data = { effectivePermissions: ["therapy.readwrite"] };
    insulinsCurrent = [];
    catalogCurrent = [];
    nameMatches = {};
  });

  it("shows the list to a reader who cannot change it, with no action", async () => {
    pageState.data = { effectivePermissions: ["therapy.read"] };
    insulinsCurrent = [{ id: "i1", name: "Fiasp", insulinCategory: "RapidActing" }];
    await render(PatientInsulinManager, { variant: "dialog" });

    await expect.element(page.getByText("Fiasp", { exact: true })).toBeVisible();
    expect(page.getByRole("button").elements()).toHaveLength(0);
  });

  it("does not ask a reader who cannot change it to add the first insulin", async () => {
    pageState.data = { effectivePermissions: ["therapy.read"] };
    await render(PatientInsulinManager, { variant: "dialog" });

    await expect.element(page.getByText("No insulins added yet")).toBeVisible();
    expect(page.getByText(/to get started/).elements()).toHaveLength(0);
    expect(page.getByRole("button").elements()).toHaveLength(0);
  });

  it.each(["inline", "dialog"] as const)(
    "deletes an insulin in the %s variant only after the reader confirms its name",
    async (variant) => {
      insulinsCurrent = [
        { id: "i0", name: "Lantus", insulinCategory: "LongActing" },
        { id: "i1", name: "Fiasp", insulinCategory: "RapidActing" },
      ];
      await render(PatientInsulinManager, { variant });

      await page.getByRole("button", { name: "Delete Fiasp" }).click();
      const confirm = page.getByRole("alertdialog");
      await expect.element(confirm).toMatchTextContent("Fiasp");
      expect(deleteInsulin).not.toHaveBeenCalled();
      await confirm.getByRole("button", { name: "Delete", exact: true }).click();

      expect(deleteInsulin).toHaveBeenCalledExactlyOnceWith("i1");
      await expect.element(confirm).not.toBeInTheDocument();
    }
  );

  it.each(["inline", "dialog"] as const)(
    "lists the action time of an insulin in the %s variant",
    async (variant) => {
      insulinsCurrent = [
        { id: "i1", name: "Fiasp", insulinCategory: "RapidActing", dia: 4, peak: 75 },
      ];
      await render(PatientInsulinManager, { variant });

      await expect.element(page.getByText(/DIA 4h/)).toBeVisible();
    }
  );

  describe("inline variant", () => {
    it("names an insulin with no name as unknown", async () => {
      insulinsCurrent = [
        {
          id: "i1",
          name: "Fiasp",
          insulinCategory: "RapidActing",
          role: "Bolus",
          dia: 4,
          isPrimary: true,
        },
        { id: "i2", name: "", insulinCategory: "LongActing", role: "Basal" },
      ];
      await render(PatientInsulinManager, { variant: "inline" });

      await expect.element(page.getByText("Fiasp")).toBeVisible();
      await expect.element(page.getByText("Unknown insulin")).toBeVisible();
    });

    it("opens the add form with its fields and a disabled add button", async () => {
      await render(PatientInsulinManager, { variant: "inline" });

      await page.getByRole("button", { name: "Add insulin" }).click();

      await expect.element(page.getByText("Add an insulin")).toBeVisible();
      await expect.element(page.getByText("Brand / name")).toBeVisible();
      await expect.element(page.getByText("Duration of insulin action")).toBeVisible();
      await expect.element(page.getByText("Start date")).not.toBeInTheDocument();
      await expect.element(page.getByRole("button", { name: "Add insulin" })).toBeDisabled();
    });

    it("closes the add form on cancel", async () => {
      await render(PatientInsulinManager, { variant: "inline" });

      await page.getByRole("button", { name: "Add insulin" }).click();
      await page.getByRole("button", { name: "Cancel" }).click();

      await expect.element(page.getByText("Add an insulin")).not.toBeInTheDocument();
    });
  });

  describe("action time", () => {
    const humalog = {
      id: "f1",
      name: "Humalog",
      category: "RapidActing",
      defaultDia: 3.5,
      defaultPeak: 65,
      curve: "rapid-acting",
      concentration: 100,
    };
    const noLabelValues = {
      id: "f2",
      name: "Premix 30",
      category: "RapidActing",
      concentration: 100,
    };

    it.each([
      ["dialog", "Add insulin"],
      ["inline", "Add insulin"],
    ] as const)(
      "starts the %s form with no action time, peak or curve",
      async (variant, opener) => {
        await render(PatientInsulinManager, { variant });

        await page.getByRole("button", { name: opener }).click();

        await expect.element(page.getByLabelText("Duration of insulin action")).toHaveValue(null);
        await expect.element(page.getByLabelText("Peak")).toHaveValue(null);
      }
    );

    it("saves no action time, peak or curve for an insulin the person leaves without them", async () => {
      await render(PatientInsulinManager, { variant: "dialog" });

      await page.getByRole("button", { name: "Add insulin" }).click();
      await overlayFocused();
      await page.getByLabelText("Brand / name").fill("Custom insulin");
      await page.getByRole("button", { name: "Add Insulin", exact: true }).click();

      await vi.waitFor(() => expect(createInsulin).toHaveBeenCalledOnce());
      const sent = createInsulin.mock.calls[0][0];
      expect(sent.name).toBe("Custom insulin");
      expect(sent.dia).toBeUndefined();
      expect(sent.peak).toBeUndefined();
      expect(sent.curve).toBeUndefined();
    });

    it("keeps them empty when the category changes with no formulation picked", async () => {
      await render(PatientInsulinManager, { variant: "dialog" });

      await page.getByRole("button", { name: "Add insulin" }).click();
      await page.getByLabelText("Category").click();
      await page
        .getByRole("option", { name: /Long acting/ })
        .first()
        .click();

      await expect.element(page.getByLabelText("Duration of insulin action")).toHaveValue(null);
      await expect.element(page.getByLabelText("Peak")).toHaveValue(null);
    });

    it.each(["inline", "dialog"] as const)(
      "empties them in the %s form when the category changes, and makes an ultra-long-acting insulin basal",
      async (variant) => {
        catalogCurrent = [humalog];
        await render(PatientInsulinManager, { variant });

        await page.getByRole("button", { name: "Add insulin" }).click();
        await page.getByLabelText("Category").click();
        await page.getByRole("option", { name: /Rapid acting/ }).click();
        await page.getByLabelText("Formulation").click();
        await page.getByRole("option", { name: /Humalog/ }).click();
        await expect.element(page.getByLabelText("Duration of insulin action")).toHaveValue(3.5);
        await expect
          .element(page.getByLabelText("Role", { exact: true }))
          .toMatchTextContent("Bolus");

        await page.getByLabelText("Category").click();
        await page.getByRole("option", { name: /Ultra long acting/ }).click();

        await expect
          .element(page.getByLabelText("Role", { exact: true }))
          .toMatchTextContent("Basal");
        await expect.element(page.getByLabelText("Duration of insulin action")).toHaveValue(null);
        await expect.element(page.getByLabelText("Peak")).toHaveValue(null);
      }
    );

    it("lists each formulation with its own action time and peak", async () => {
      catalogCurrent = [humalog];
      await render(PatientInsulinManager, { variant: "dialog" });

      await page.getByRole("button", { name: "Add insulin" }).click();
      await page.getByLabelText("Formulation").click();

      await expect
        .element(page.getByRole("option", { name: /Humalog/ }))
        .toMatchTextContent("DIA 3.5h · Peak 65min · U-100");
    });

    it("fills them from the formulation's own label values, and leaves empty what it has none of", async () => {
      catalogCurrent = [humalog, noLabelValues];
      await render(PatientInsulinManager, { variant: "dialog" });

      await page.getByRole("button", { name: "Add insulin" }).click();
      await page.getByLabelText("Formulation").click();
      await page.getByRole("option", { name: /Humalog/ }).click();
      await expect.element(page.getByLabelText("Duration of insulin action")).toHaveValue(3.5);
      await expect.element(page.getByLabelText("Peak")).toHaveValue(65);

      await page.getByLabelText("Formulation").click();
      await page.getByRole("option", { name: /Premix 30/ }).click();
      await expect.element(page.getByLabelText("Duration of insulin action")).toHaveValue(null);
      await expect.element(page.getByLabelText("Peak")).toHaveValue(null);
    });
  });

  describe("concentration", () => {
    const humalogU200 = {
      id: "f3",
      name: "Humalog U200",
      category: "RapidActing",
      defaultDia: 4,
      defaultPeak: 75,
      curve: "rapid-acting",
      concentration: 200,
    };

    it("starts empty, and an insulin with no formulation sends none", async () => {
      await render(PatientInsulinManager, { variant: "dialog" });

      await page.getByRole("button", { name: "Add insulin" }).click();
      await overlayFocused();
      await expect.element(page.getByLabelText("Concentration")).toHaveValue(null);
      await page.getByLabelText("Brand / name").fill("Own mix");
      await page.getByRole("button", { name: "Add Insulin", exact: true }).click();

      await vi.waitFor(() => expect(createInsulin).toHaveBeenCalledOnce());
      expect(createInsulin.mock.calls[0][0].concentration).toBeUndefined();
    });

    it("takes the formulation's own concentration, and sends it", async () => {
      catalogCurrent = [humalogU200];
      await render(PatientInsulinManager, { variant: "dialog" });

      await page.getByRole("button", { name: "Add insulin" }).click();
      await page.getByLabelText("Formulation").click();
      await page.getByRole("option", { name: /Humalog U200/ }).click();
      await expect.element(page.getByLabelText("Concentration")).toHaveValue(200);
      await page.getByRole("button", { name: "Add Insulin", exact: true }).click();

      await vi.waitFor(() => expect(createInsulin).toHaveBeenCalledOnce());
      expect(createInsulin.mock.calls[0][0].concentration).toBe(200);
    });

    it.each([
      ["inline", "Add insulin"],
      ["dialog", "Add insulin"],
    ] as const)(
      "empties with the formulation's other values when the category changes, %s",
      async (variant, opener) => {
        catalogCurrent = [humalogU200];
        await render(PatientInsulinManager, { variant });

        await page.getByRole("button", { name: opener }).click();
        if (variant === "dialog") await overlayFocused();
        await page.getByLabelText("Category").click();
        await page.getByRole("option", { name: /Rapid acting/ }).click();
        await page.getByLabelText("Formulation").click();
        await page.getByRole("option", { name: /Humalog U200/ }).click();
        await expect.element(page.getByLabelText("Concentration")).toHaveValue(200);
        await page.getByLabelText("Category").click();
        await page
          .getByRole("option", { name: /Long acting/ })
          .first()
          .click();

        await expect.element(page.getByLabelText("Concentration")).toHaveValue(null);
      }
    );

    it("empties again when the person clears the field", async () => {
      catalogCurrent = [humalogU200];
      await render(PatientInsulinManager, { variant: "dialog" });

      await page.getByRole("button", { name: "Add insulin" }).click();
      await overlayFocused();
      await page.getByLabelText("Formulation").click();
      await page.getByRole("option", { name: /Humalog U200/ }).click();
      await page.getByLabelText("Concentration").fill("");
      await page.getByRole("button", { name: "Add Insulin", exact: true }).click();

      await vi.waitFor(() => expect(createInsulin).toHaveBeenCalledOnce());
      expect(createInsulin.mock.calls[0][0].concentration).toBeUndefined();
    });
  });

  describe("a value between the round ones", () => {
    const dia = page.getByLabelText("Duration of insulin action");
    const peak = page.getByLabelText("Peak");
    const concentration = page.getByLabelText("Concentration");

    it.each(["inline", "dialog"] as const)("is saved for a new insulin, %s", async (variant) => {
      await render(PatientInsulinManager, { variant });

      await page.getByRole("button", { name: "Add insulin" }).click();
      if (variant === "dialog") await overlayFocused();
      else {
        await page.getByLabelText("Category").click();
        await page.getByRole("option", { name: /Rapid acting/ }).click();
      }
      await page.getByLabelText("Brand / name").fill("Diluted");
      await dia.fill("4.2");
      await peak.fill("52");
      await concentration.fill("40");
      const add = variant === "dialog" ? "Add Insulin" : "Add insulin";
      await page.getByRole("button", { name: add, exact: true }).click();

      await vi.waitFor(() => expect(createInsulin).toHaveBeenCalledOnce());
      expect(createInsulin.mock.calls[0][0]).toMatchObject({
        dia: 4.2,
        peak: 52,
        concentration: 40,
      });
    });

    const stored = {
      id: "0192f0e4-0000-7000-8000-000000000003",
      name: "Diluted",
      insulinCategory: "RapidActing",
      role: "Bolus",
      isOwnInsulin: true,
    };

    it.each([
      { dia: 4.25, peak: 52, concentration: 10 },
      { dia: 0, peak: 0, concentration: undefined },
    ])("does not hold the save of another change, %o", async (values) => {
      insulinsCurrent = [{ ...stored, ...values }];
      await render(PatientInsulinManager, { variant: "dialog" });

      await page.getByRole("button", { name: "Edit insulin" }).click();
      await overlayFocused();
      await expect.element(dia).toHaveValue(values.dia || null);
      await expect.element(peak).toHaveValue(values.peak || null);
      await page.getByLabelText("Notes").fill("Mixed at home");
      await page.getByRole("button", { name: "Update Insulin" }).click();

      await vi.waitFor(() => expect(updateInsulin).toHaveBeenCalledOnce());
      const { request } = updateInsulin.mock.calls[0][0];
      expect(request.notes).toBe("Mixed at home");
      expect(request.dia).toBe(values.dia || undefined);
      expect(request.peak).toBe(values.peak || undefined);
      expect(request.concentration).toBe(values.concentration);
    });

    it.each([
      [dia, "0.4"],
      [dia, "49"],
      [peak, "-5"],
      [peak, "52.5"],
      [concentration, "0"],
      [concentration, "40.5"],
    ])("is refused when the API cannot take it, %#", async (field, value) => {
      insulinsCurrent = [{ ...stored, dia: 4, peak: 55, concentration: 100 }];
      await render(PatientInsulinManager, { variant: "dialog" });

      await page.getByRole("button", { name: "Edit insulin" }).click();
      await overlayFocused();
      await field.fill(value);

      await expect.element(field).toBeInvalid();
    });
  });

  describe("own insulin", () => {
    const ownLabel = "This is my own insulin, not a catalog one";

    beforeEach(() => {
      catalogCurrent = [
        { id: "f1", name: "Humalog", category: "RapidActing", concentration: 100 },
        { id: "f2", name: "NovoRapid", category: "RapidActing", concentration: 100 },
      ];
    });

    it("offers no catalog entry for a custom insulin", async () => {
      await render(PatientInsulinManager, { variant: "dialog" });

      await page.getByRole("button", { name: "Add insulin" }).click();
      await page.getByLabelText("Formulation").click();

      await expect.element(page.getByRole("option", { name: /Humalog/ })).toBeVisible();
      expect(page.getByRole("option", { name: /Custom/ }).elements()).toHaveLength(0);
    });

    it("shows the checkbox, unchecked, on a new insulin", async () => {
      await render(PatientInsulinManager, { variant: "dialog" });

      await page.getByRole("button", { name: "Add insulin" }).click();

      await expect.element(page.getByRole("checkbox", { name: ownLabel })).not.toBeChecked();
    });

    it("checks it for a typed new insulin with no formulation, and sends the flag", async () => {
      await render(PatientInsulinManager, { variant: "dialog" });

      await page.getByRole("button", { name: "Add insulin" }).click();
      await overlayFocused();
      await page.getByLabelText("Brand / name").fill("Fiasp (diluted U10)");

      await expect.element(page.getByRole("checkbox", { name: ownLabel })).toBeChecked();
      await page.getByRole("button", { name: "Add Insulin", exact: true }).click();

      await vi.waitFor(() => expect(createInsulin).toHaveBeenCalledOnce());
      expect(createInsulin.mock.calls[0][0].isOwnInsulin).toBe(true);
      expect(createInsulin.mock.calls[0][0].formulationId).toBeUndefined();
    });

    it("unchecks it when a formulation is picked", async () => {
      await render(PatientInsulinManager, { variant: "dialog" });

      await page.getByRole("button", { name: "Add insulin" }).click();
      await overlayFocused();
      await page.getByLabelText("Brand / name").fill("Fiasp (diluted U10)");
      await expect.element(page.getByRole("checkbox", { name: ownLabel })).toBeChecked();
      await page.getByLabelText("Formulation").click();
      await page.getByRole("option", { name: /Humalog/ }).click();

      await expect.element(page.getByRole("checkbox", { name: ownLabel })).not.toBeChecked();
    });

    it("leaves the name locked for a formulation and editable once it is checked", async () => {
      await render(PatientInsulinManager, { variant: "dialog" });

      await page.getByRole("button", { name: "Add insulin" }).click();
      await page.getByLabelText("Formulation").click();
      await page.getByRole("option", { name: /Humalog/ }).click();
      await expect.element(page.getByLabelText("Brand / name")).toHaveAttribute("readonly");

      await page.getByRole("checkbox", { name: ownLabel }).click();

      await expect.element(page.getByLabelText("Brand / name")).not.toHaveAttribute("readonly");
    });

    it("keeps it unchecked for a typed name once the person has unchecked it", async () => {
      await render(PatientInsulinManager, { variant: "dialog" });

      await page.getByRole("button", { name: "Add insulin" }).click();
      await overlayFocused();
      await page.getByLabelText("Brand / name").fill("F");
      await page.getByRole("checkbox", { name: ownLabel }).click();
      await page.getByLabelText("Brand / name").fill("Fiasp");

      await expect.element(page.getByRole("checkbox", { name: ownLabel })).not.toBeChecked();
    });

    it("shows an own insulin being edited as checked, with an editable name", async () => {
      insulinsCurrent = [
        {
          id: "i1",
          name: "Fiasp (diluted U10)",
          insulinCategory: "RapidActing",
          role: "Bolus",
          isOwnInsulin: true,
        },
      ];
      await render(PatientInsulinManager, { variant: "dialog" });

      await page.getByRole("button", { name: "Edit insulin" }).click();

      await expect.element(page.getByRole("checkbox", { name: ownLabel })).toBeChecked();
      await expect.element(page.getByLabelText("Brand / name")).not.toHaveAttribute("readonly");
    });

    it("does not check an existing insulin when its name is edited", async () => {
      insulinsCurrent = [
        { id: "i1", name: "Fiasp", insulinCategory: "RapidActing", role: "Bolus" },
      ];
      await render(PatientInsulinManager, { variant: "dialog" });

      await page.getByRole("button", { name: "Edit insulin" }).click();
      await overlayFocused();
      await page.getByLabelText("Brand / name").fill("Fiasp 2");

      await expect.element(page.getByRole("checkbox", { name: ownLabel })).not.toBeChecked();
    });

    it("keeps an own insulin's box ticked when its category changes, and saves the flag", async () => {
      insulinsCurrent = [
        {
          id: "i1",
          name: "Fiasp (diluted U10)",
          insulinCategory: "RapidActing",
          role: "Bolus",
          isOwnInsulin: true,
        },
      ];
      await render(PatientInsulinManager, { variant: "dialog" });

      await page.getByRole("button", { name: "Edit insulin" }).click();
      await page.getByLabelText("Category").click();
      await page
        .getByRole("option", { name: /Long acting/ })
        .first()
        .click();
      await expect.element(page.getByRole("checkbox", { name: ownLabel })).toBeChecked();
      await page.getByLabelText("Brand / name").fill("Fiasp (diluted U10)");
      await page.getByRole("button", { name: "Update Insulin", exact: true }).click();

      await vi.waitFor(() => expect(updateInsulin).toHaveBeenCalledOnce());
      expect(updateInsulin.mock.calls[0][0].request.isOwnInsulin).toBe(true);
    });

    it("saves an own insulin as not own once its box is unticked", async () => {
      insulinsCurrent = [
        {
          id: "i1",
          name: "Fiasp (diluted U10)",
          insulinCategory: "RapidActing",
          role: "Bolus",
          isOwnInsulin: true,
        },
      ];
      await render(PatientInsulinManager, { variant: "dialog" });

      await page.getByRole("button", { name: "Edit insulin" }).click();
      await page.getByRole("checkbox", { name: ownLabel }).click();
      await expect.element(page.getByRole("checkbox", { name: ownLabel })).not.toBeChecked();
      await page.getByRole("button", { name: "Update Insulin", exact: true }).click();

      await vi.waitFor(() => expect(updateInsulin).toHaveBeenCalledOnce());
      expect(updateInsulin.mock.calls[0][0].request.isOwnInsulin).toBeFalsy();
    });

    it("checks it for a typed new insulin in the inline form", async () => {
      await render(PatientInsulinManager, { variant: "inline" });

      await page.getByRole("button", { name: "Add insulin" }).click();
      await page.getByLabelText("Brand / name").fill("My mix");

      await expect.element(page.getByRole("checkbox", { name: ownLabel })).toBeChecked();
    });
  });

  describe("catalog match for a typed name", () => {
    const ownLabel = "This is my own insulin, not a catalog one";
    const humalog = {
      id: "humalog",
      name: "Humalog (Insulin Lispro)",
      category: "RapidActing",
      defaultDia: 4,
      defaultPeak: 75,
      curve: "rapid-acting",
      concentration: 100,
    };
    const lantus = {
      id: "lantus",
      name: "Lantus (Insulin Glargine)",
      category: "LongActing",
      defaultDia: 24,
      concentration: 100,
    };
    const offer = "This name is in the catalog as Humalog (Insulin Lispro).";

    beforeEach(() => {
      catalogCurrent = [humalog, lantus];
      nameMatches = { Humalog: humalog, Lantus: lantus };
    });

    it("offers the formulation a typed catalog name holds", async () => {
      await render(PatientInsulinManager, { variant: "dialog" });

      await page.getByRole("button", { name: "Add insulin" }).click();
      await overlayFocused();
      await page.getByLabelText("Brand / name").fill("Humalog");

      await expect.element(page.getByText(offer)).toBeVisible();
    });

    it("offers nothing for a name the catalog does not hold", async () => {
      await render(PatientInsulinManager, { variant: "dialog" });

      await page.getByRole("button", { name: "Add insulin" }).click();
      await overlayFocused();
      await page.getByLabelText("Brand / name").fill("Fiasp (diluted U10)");

      await expect.element(page.getByRole("checkbox", { name: ownLabel })).toBeChecked();
      await expect.element(page.getByText(/This name is in the catalog/)).not.toBeInTheDocument();
    });

    it("links the formulation and clears the own flag when the person accepts", async () => {
      await render(PatientInsulinManager, { variant: "dialog" });

      await page.getByRole("button", { name: "Add insulin" }).click();
      await overlayFocused();
      await page.getByLabelText("Brand / name").fill("Humalog");
      await page.getByRole("button", { name: "Use Humalog (Insulin Lispro)" }).click();

      await expect.element(page.getByRole("checkbox", { name: ownLabel })).not.toBeChecked();
      await expect.element(page.getByText(offer)).not.toBeInTheDocument();
      await page.getByRole("button", { name: "Add Insulin", exact: true }).click();

      await vi.waitFor(() => expect(createInsulin).toHaveBeenCalledOnce());
      const sent = createInsulin.mock.calls[0][0];
      expect(sent.formulationId).toBe("humalog");
      expect(sent.insulinCategory).toBe("RapidActing");
      expect(sent.isOwnInsulin).toBeFalsy();
    });

    it("keeps the insulin as the person's own when they decline", async () => {
      await render(PatientInsulinManager, { variant: "dialog" });

      await page.getByRole("button", { name: "Add insulin" }).click();
      await overlayFocused();
      await page.getByLabelText("Brand / name").fill("Humalog");
      await page.getByRole("button", { name: "Keep as my own" }).click();

      await expect.element(page.getByText(offer)).not.toBeInTheDocument();
      await expect.element(page.getByRole("checkbox", { name: ownLabel })).toBeChecked();
      await page.getByRole("button", { name: "Add Insulin", exact: true }).click();

      await vi.waitFor(() => expect(createInsulin).toHaveBeenCalledOnce());
      const sent = createInsulin.mock.calls[0][0];
      expect(sent.isOwnInsulin).toBe(true);
      expect(sent.formulationId).toBeUndefined();
    });

    it.each([
      ["dialog", "Add insulin", "Add Insulin"],
      ["inline", "Add insulin", "Add insulin"],
    ] as const)(
      "moves the %s form to the formulation's category and role when the person accepts",
      async (variant, opener, submit) => {
        await render(PatientInsulinManager, { variant });

        await page.getByRole("button", { name: opener }).click();
        await page.getByLabelText("Brand / name").fill("Lantus");
        await page.getByRole("button", { name: "Use Lantus (Insulin Glargine)" }).click();

        await expect.element(page.getByLabelText("Category")).toMatchTextContent("Long acting");
        await expect
          .element(page.getByLabelText("Brand / name"))
          .toHaveValue("Lantus (Insulin Glargine)");
        await page.getByRole("button", { name: submit, exact: true }).click();

        await vi.waitFor(() => expect(createInsulin).toHaveBeenCalledOnce());
        const sent = createInsulin.mock.calls[0][0];
        expect(sent.insulinCategory).toBe("LongActing");
        expect(sent.role).toBe("Basal");
        expect(sent.formulationId).toBe("lantus");
        expect(sent.isOwnInsulin).toBeFalsy();
      }
    );

    it("withdraws the offer when the name changes without typing", async () => {
      await render(PatientInsulinManager, { variant: "dialog" });

      await page.getByRole("button", { name: "Add insulin" }).click();
      await overlayFocused();
      await page.getByLabelText("Brand / name").fill("Humalog");
      await expect.element(page.getByText(offer)).toBeVisible();
      await page.getByLabelText("Category").click();
      await page
        .getByRole("option", { name: /Long acting/ })
        .first()
        .click();

      await expect.element(page.getByText(offer)).not.toBeInTheDocument();
    });

    it("offers it again when the person changes the name after declining", async () => {
      nameMatches = { Humalog: humalog, "Humalog KwikPen": humalog };
      await render(PatientInsulinManager, { variant: "dialog" });

      await page.getByRole("button", { name: "Add insulin" }).click();
      await overlayFocused();
      await page.getByLabelText("Brand / name").fill("Humalog");
      await page.getByRole("button", { name: "Keep as my own" }).click();
      await page.getByLabelText("Brand / name").fill("Humalog KwikPen");

      await expect.element(page.getByText(offer)).toBeVisible();
    });

    it("offers nothing for a saved own insulin until its name is edited", async () => {
      insulinsCurrent = [
        {
          id: "i1",
          name: "Humalog",
          insulinCategory: "RapidActing",
          role: "Bolus",
          isOwnInsulin: true,
        },
      ];
      await render(PatientInsulinManager, { variant: "dialog" });

      await page.getByRole("button", { name: "Edit insulin" }).click();
      await overlayFocused();
      await expect.element(page.getByRole("checkbox", { name: ownLabel })).toBeChecked();
      await expect.element(page.getByText(/This name is in the catalog/)).not.toBeInTheDocument();

      await page.getByLabelText("Brand / name").fill("Humalog");

      await expect.element(page.getByText(offer)).toBeVisible();
    });

    it("offers the formulation in the inline form too", async () => {
      await render(PatientInsulinManager, { variant: "inline" });

      await page.getByRole("button", { name: "Add insulin" }).click();
      await page.getByLabelText("Brand / name").fill("Humalog");

      await expect.element(page.getByText(offer)).toBeVisible();
    });
  });

  describe("usage dates", () => {
    const reason = "The end date is before the start date.";

    it("shows the reason at the end date and offers no save until it is corrected", async () => {
      await render(PatientInsulinManager, { variant: "dialog" });

      await page.getByRole("button", { name: "Add insulin" }).click();
      await overlayFocused();
      const save = page.getByRole("button", { name: "Add Insulin", exact: true });
      const end = page.getByLabelText("End date");
      await page.getByLabelText("Start date").fill("2026-03-10");
      await expect.element(save).toBeEnabled();

      await end.fill("2026-03-09");
      await expect.element(page.getByText(reason)).toBeVisible();
      await expect.element(end).toHaveAttribute("aria-invalid", "true");
      await expect.element(end).toHaveAccessibleDescription(reason);
      await expect.element(save).toBeDisabled();

      await end.fill("2026-03-10");
      await expect.element(page.getByText(reason)).not.toBeInTheDocument();
      await expect.element(save).toBeEnabled();
    });

    it("opens a stored insulin that ends before it starts, and lets the person correct it", async () => {
      insulinsCurrent = [
        { id: "i1", name: "Fiasp", startDate: "2026-03-10", endDate: "2026-03-09" },
      ];
      await render(PatientInsulinManager, { variant: "dialog" });

      await page.getByRole("button", { name: "Edit insulin" }).click();
      const save = page.getByRole("button", { name: "Update Insulin", exact: true });
      await expect.element(page.getByLabelText("End date")).toHaveValue("2026-03-09");
      await expect.element(page.getByText(reason)).toBeVisible();
      await expect.element(save).toBeDisabled();

      await page.getByLabelText("End date").fill("");
      await expect.element(page.getByText(reason)).not.toBeInTheDocument();
      await expect.element(save).toBeEnabled();
    });
  });

  describe("dialog variant", () => {
    it("opens an add dialog with the extended fields", async () => {
      await render(PatientInsulinManager, { variant: "dialog" });

      await expect.element(page.getByText(/No insulins added yet/)).toBeVisible();
      await page.getByRole("button", { name: "Add insulin" }).click();

      await expect.element(page.getByRole("heading", { name: "Add insulin" })).toBeVisible();
      await expect.element(page.getByText("Add an insulin to your patient record.")).toBeVisible();
      await expect.element(page.getByLabelText("Start date")).toBeVisible();
      await expect.element(page.getByLabelText("End date")).toBeVisible();
    });

    it("shows why the server refused the change, and stays open", async () => {
      updateInsulin.mockRejectedValueOnce({
        status: 400,
        body: { message: "Duration is too long" },
      });
      insulinsCurrent = [
        {
          id: "i1",
          name: "Tresiba",
          insulinCategory: "UltraLongActing",
          role: "Basal",
          isCurrent: true,
          dia: 42,
        },
      ];
      await render(PatientInsulinManager, { variant: "dialog" });

      await expect.element(page.getByText("Tresiba")).toBeVisible();
      await page.getByRole("button", { name: "Edit insulin" }).click();
      await page.getByRole("button", { name: "Update Insulin" }).click();

      await expect.element(page.getByRole("alert")).toMatchTextContent("Duration is too long");
      await expect.element(page.getByRole("heading", { name: "Edit insulin" })).toBeVisible();
    });

    it("gives back every stored value of an insulin that is saved with no change", async () => {
      const stored = {
        name: "Toujeo (Insulin Glargine)",
        insulinCategory: "UltraLongActing",
        formulationId: "toujeo",
        role: "Basal",
        dia: 36,
        peak: 720,
        curve: "bilinear",
        concentration: 300,
        isPrimary: true,
        startDate: "2026-01-15",
        endDate: "2026-06-20",
        notes: "In the evening",
      };
      catalogCurrent = [{ id: "toujeo", name: stored.name, category: "UltraLongActing" }];
      insulinsCurrent = [{ id: "i1", ...stored, isCurrent: false }];
      await render(PatientInsulinManager, { variant: "dialog" });

      await page.getByRole("button", { name: "Edit insulin" }).click();
      await expect.element(page.getByLabelText("Category")).toMatchTextContent("Ultra long acting");
      await expect.element(page.getByLabelText("Concentration")).toHaveValue(300);
      await expect
        .element(page.getByRole("checkbox", { name: "Currently in use" }))
        .not.toBeChecked();
      await page.getByRole("button", { name: "Update Insulin", exact: true }).click();

      await vi.waitFor(() => expect(updateInsulin).toHaveBeenCalledOnce());
      expect(updateInsulin.mock.calls[0][0]).toEqual({ id: "i1", request: stored });
    });

    it("opens an edit dialog filled from the insulin", async () => {
      insulinsCurrent = [
        {
          id: "i1",
          name: "Tresiba",
          insulinCategory: "UltraLongActing",
          role: "Basal",
          isCurrent: true,
          dia: 42,
          startDate: "2026-01-15T00:00:00Z",
        },
      ];
      await render(PatientInsulinManager, { variant: "dialog" });

      await expect.element(page.getByText("Tresiba")).toBeVisible();
      await page.getByRole("button", { name: "Edit insulin" }).click();

      await expect.element(page.getByRole("heading", { name: "Edit insulin" })).toBeVisible();
      await expect.element(page.getByLabelText("Brand / name")).toHaveValue("Tresiba");
      await expect.element(page.getByLabelText("Start date")).toHaveValue("2026-01-15");
    });
  });

  describe.each(["America/Los_Angeles", "Australia/Adelaide"])("in %s", (timezoneId) => {
    beforeEach(async () => {
      await cdp().send("Emulation.setTimezoneOverride", { timezoneId });
    });
    afterEach(async () => {
      await cdp().send("Emulation.setTimezoneOverride", { timezoneId: "" });
    });

    it("shows the first and the last day as they were entered", async () => {
      insulinsCurrent = [
        {
          id: "i1",
          name: "Lantus",
          insulinCategory: "LongActing",
          startDate: "2026-11-01",
          endDate: "2026-12-10",
        },
      ];
      await render(PatientInsulinManager, { variant: "dialog" });

      await expect.element(page.getByText("From Nov 1, 2026")).toBeVisible();
      await expect.element(page.getByText("Until Dec 10, 2026")).toBeVisible();
    });
  });
});

describe.each(["inline", "dialog"] as const)("a list that is not read, %s", (variant) => {
  afterEach(() => {
    unread = undefined;
  });

  it("does not say that it is empty while it loads", async () => {
    unread = pendingQuery();
    await render(PatientInsulinManager, { variant });

    await expect.element(page.getByRole("status", { name: "Loading" })).toBeVisible();
    expect(page.getByText(/insulins added yet/).elements()).toHaveLength(0);
  });

  it("says that it could not be read after a failure", async () => {
    unread = remoteQueryError(new Error("no answer"));
    await render(PatientInsulinManager, { variant });

    await expect.element(page.getByText(/Could not load the insulins/)).toBeVisible();
    expect(page.getByText(/insulins added yet/).elements()).toHaveLength(0);
  });

  it("keeps the list when only a later read failed", async () => {
    unread = remoteQuery(() => [{ id: "i1", name: "Fiasp", insulinCategory: "RapidActing" }], {
      error: () => new Error("no answer"),
    });
    await render(PatientInsulinManager, { variant });

    await expect.element(page.getByText(/Fiasp/).first()).toBeVisible();
    expect(page.getByText(/Could not load/).elements()).toHaveLength(0);
  });
});

describe("on a phone", () => {
  onPhone();

  it("puts the buttons of an insulin below its name in the width that a card leaves", async () => {
    await page.viewport(286, 800);
    pageState.data = { effectivePermissions: ["therapy.readwrite"] };
    insulinsCurrent = [{ id: "i1", name: "Fiasp", insulinCategory: "RapidActing" }];
    await render(PatientInsulinManager, { variant: "dialog" });

    const name = page.getByText("Fiasp", { exact: true }).element();
    expect(isBelow(page.getByRole("button", { name: "Delete Fiasp" }).element(), name)).toBe(true);
  });
});
