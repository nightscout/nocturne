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

// Mock the generated remote functions before importing the component. DeviceListState reads
// getDevices()/getDiscoveredSources() as reactive queries (`.current`) and calls reorderDevices()
// as a command. The spies are hoisted with the `vi.mock` call that reaches them: the factory runs
// while the component is imported, which is before a module-level `const` is initialised.
const { reorderDevices, deleteDevice, createDevice, setPrimaryCgm, clearPrimaryCgm } = vi.hoisted(
  () => ({
    setPrimaryCgm: vi.fn().mockResolvedValue(undefined),
    clearPrimaryCgm: vi.fn().mockResolvedValue(undefined),
    createDevice: vi.fn(),
    reorderDevices: vi.fn().mockResolvedValue([]),
    deleteDevice: vi.fn().mockResolvedValue(undefined),
  })
);

let devicesCurrent: unknown[] = [];
/** Stands in for the read of the devices when it has no answer. */
let unread: unknown;
let discoveredCurrent: unknown[] = [];
let primaryCurrent: unknown;

vi.mock("#lib/api/generated/patientRecords.generated.remote.js", () => ({
  getDevices: () => unread ?? remoteQuery(() => devicesCurrent),
  getDiscoveredSources: () => remoteQuery(() => discoveredCurrent),
  createDevice: remoteForm((data: unknown) => createDevice(data)),
  updateDevice: remoteForm(),
  deleteDevice: (...args: unknown[]) => deleteDevice(...args),
  reorderDevices: (...args: unknown[]) => reorderDevices(...args),
  getPrimaryCgm: () => remoteQuery(() => primaryCurrent),
  setPrimaryCgm: (...args: unknown[]) => setPrimaryCgm(...args),
  clearPrimaryCgm: (...args: unknown[]) => clearPrimaryCgm(...args),
}));

vi.mock("#lib/api/generated/summaries.generated.remote.js", () => ({
  getSummary: () => ({ refresh: () => Promise.reject(new Error("summary down")) }),
}));

let catalogCurrent: unknown[] = [];

vi.mock("#lib/api/generated/deviceCatalogs.generated.remote.js", () => ({
  getCatalog: () => remoteQuery(() => catalogCurrent),
}));

import PatientDeviceManager from "./PatientDeviceManager.svelte";

function makeDevice(id: string, over: Record<string, unknown> = {}) {
  return {
    id,
    deviceCategory: "cgm",
    manufacturer: "Dexcom",
    model: "G7",
    isCurrent: true,
    rank: null,
    ...over,
  };
}

describe("PatientDeviceManager", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    pageState.data = { effectivePermissions: ["devices.readwrite"] };
    devicesCurrent = [];
    discoveredCurrent = [];
    catalogCurrent = [];
    primaryCurrent = undefined;
  });

  it("shows the list to a reader who cannot change it, with no action", async () => {
    pageState.data = { effectivePermissions: ["devices.read"] };
    devicesCurrent = [makeDevice("d1"), makeDevice("d2", { model: "G6" })];
    discoveredCurrent = [{ dataSource: "dexcom-connector", device: "G7-ABC", readingCount: 42 }];
    await render(PatientDeviceManager, { variant: "dialog" });

    await expect.element(page.getByText("G7-ABC", { exact: true })).toBeVisible();
    expect(page.getByRole("button").elements()).toHaveLength(0);
    expect(page.getByText(/Register one/).elements()).toHaveLength(0);
  });

  it("does not ask a reader who cannot change it to add the first device", async () => {
    pageState.data = { effectivePermissions: ["devices.read"] };
    await render(PatientDeviceManager, { variant: "dialog" });

    await expect.element(page.getByText("No devices added yet")).toBeVisible();
    expect(page.getByText(/to get started/).elements()).toHaveLength(0);
    expect(page.getByRole("button").elements()).toHaveLength(0);
  });

  it("lists discovered sources with reading count and last-seen", async () => {
    discoveredCurrent = [
      {
        dataSource: "dexcom-connector",
        device: "G7-ABC",
        readingCount: 42,
        lastSeen: new Date().toISOString(),
      },
    ];
    await render(PatientDeviceManager, { variant: "dialog" });

    await expect.element(page.getByText("Discovered sources")).toBeVisible();
    await expect.element(page.getByText("G7-ABC")).toBeVisible();
    await expect.element(page.getByText("42 readings")).toBeVisible();
    await expect.element(page.getByRole("button", { name: "Register as device" })).toBeVisible();
  });

  it("links a CGM to the sensor change detection setting and no other device", async () => {
    devicesCurrent = [
      makeDevice("11111111-1111-1111-1111-111111111111", { deviceCategory: "CGM" }),
      makeDevice("22222222-2222-2222-2222-222222222222", {
        deviceCategory: "InsulinPump",
        model: "Omnipod",
      }),
    ];
    await render(PatientDeviceManager, { variant: "dialog" });

    const link = page.getByRole("link", { name: "Sensor change detection" });
    await expect.element(link).toHaveAttribute("href", "/settings/data-quality");
    await expect.element(link).toBeVisible();
    expect(page.getByRole("link", { name: "Sensor change detection" }).elements()).toHaveLength(1);
  });

  it("reorders devices by persisting rank = new index", async () => {
    const a = "11111111-1111-1111-1111-111111111111";
    const b = "22222222-2222-2222-2222-222222222222";
    devicesCurrent = [makeDevice(a, { rank: 0 }), makeDevice(b, { rank: 1 })];
    await render(PatientDeviceManager, { variant: "dialog" });

    // Move the first device down: [a, b] -> [b, a] -> rank b=0, a=1.
    await page.getByRole("button", { name: "Move device down in priority" }).first().click();

    expect(reorderDevices).toHaveBeenCalledTimes(1);
    expect(reorderDevices).toHaveBeenCalledWith([
      { id: b, rank: 0 },
      { id: a, rank: 1 },
    ]);
  });

  it("fills the whole device from a catalog name picked in the combobox", async () => {
    catalogCurrent = [
      {
        id: "omnipod-dash",
        name: "Omnipod DASH",
        manufacturer: "Insulet",
        category: "InsulinPump",
        pump: { isPatch: true, components: [] },
      },
      { id: "custom-pump", name: "Custom Pump", manufacturer: "Custom", category: "InsulinPump" },
      {
        id: "dexcom-g7",
        name: "Dexcom G7",
        manufacturer: "Dexcom",
        category: "CGM",
        cgm: { hasSeparateTransmitter: false },
      },
    ];
    await render(PatientDeviceManager, { variant: "dialog" });

    await page.getByRole("button", { name: "Add device" }).click();
    await page.getByRole("combobox", { name: "Device" }).click();
    await page.getByPlaceholder("Search or type a device name...").fill("g7");

    await expect
      .element(page.getByRole("option", { name: /Omnipod DASH/ }))
      .not.toBeInTheDocument();
    await page.getByRole("option", { name: /Dexcom G7/ }).click();

    await expect
      .element(page.getByText("Also adds a sensor tracker for this model."))
      .toBeVisible();
    await expect.element(page.getByLabelText("Manufacturer")).toHaveValue("Dexcom");
    const form = new FormData(document.querySelector("form")!);
    expect(form.get("catalogId")).toBe("dexcom-g7");
    expect(form.get("model")).toBe("Dexcom G7");
    expect(form.get("deviceCategory")).toBe("CGM");
  });

  it("hides the catalog's placeholder entries and takes a name it does not list", async () => {
    catalogCurrent = [
      { id: "custom-pump", name: "Custom Pump", manufacturer: "Custom", category: "InsulinPump" },
    ];
    await render(PatientDeviceManager, { variant: "dialog" });

    await page.getByRole("button", { name: "Add device" }).click();
    await page.getByRole("combobox", { name: "Device" }).click();
    await expect.element(page.getByRole("option", { name: /Custom Pump/ })).not.toBeInTheDocument();

    await page.getByPlaceholder("Search or type a device name...").fill("Kaleido");
    await page.getByRole("option", { name: 'Use "Kaleido"' }).click();

    const form = new FormData(document.querySelector("form")!);
    expect(form.get("model")).toBe("Kaleido");
    expect(form.get("catalogId")).toBeNull();
  });

  describe.each(["inline", "dialog"] as const)("deleting a device in the %s variant", (variant) => {
    const id = "11111111-1111-1111-1111-111111111111";

    beforeEach(async () => {
      devicesCurrent = [makeDevice(id)];
      await render(PatientDeviceManager, { variant });
      await page.getByRole("button", { name: "Delete Dexcom G7" }).click();
    });

    it("deletes only after the reader confirms, with nothing to type", async () => {
      const confirm = page.getByRole("alertdialog");
      await expect.element(confirm).toBeVisible();
      expect(confirm.getByRole("textbox").elements()).toHaveLength(0);
      expect(deleteDevice).not.toHaveBeenCalled();

      await confirm.getByRole("button", { name: "Delete", exact: true }).click();

      expect(deleteDevice).toHaveBeenCalledExactlyOnceWith(id);
      await expect.element(confirm).not.toBeInTheDocument();
    });

    it("names the device in the question", async () => {
      await expect.element(page.getByRole("alertdialog")).toMatchTextContent("Dexcom G7");
    });

    it("keeps the device when the reader cancels", async () => {
      await page.getByRole("button", { name: "Cancel" }).click();

      await expect.element(page.getByRole("alertdialog")).not.toBeInTheDocument();
      expect(deleteDevice).not.toHaveBeenCalled();
    });

    it("says why the delete was refused, and stays open", async () => {
      deleteDevice.mockRejectedValueOnce({ status: 409, body: { message: "The pump is in use." } });

      await page.getByRole("button", { name: "Delete", exact: true }).click();

      await expect.element(page.getByRole("alert")).toHaveTextContent("The pump is in use.");
      await expect.element(page.getByRole("alertdialog")).toBeVisible();
    });
  });

  it("leaves the question about another device open when an earlier delete is complete", async () => {
    let finish = () => {};
    deleteDevice.mockReturnValueOnce(new Promise<void>((resolve) => (finish = () => resolve())));
    devicesCurrent = [
      makeDevice("11111111-1111-1111-1111-111111111111"),
      makeDevice("22222222-2222-2222-2222-222222222222", { model: "ONE+" }),
    ];
    await render(PatientDeviceManager, { variant: "dialog" });
    await page.getByRole("button", { name: "Delete Dexcom G7" }).click();
    await page.getByRole("button", { name: "Delete", exact: true }).click();
    await page.getByRole("button", { name: "Cancel" }).click();
    await page.getByRole("button", { name: "Delete Dexcom ONE+" }).click();
    const confirm = page.getByRole("button", { name: "Delete", exact: true });
    await expect.element(confirm).toBeDisabled();

    finish();

    await expect.element(confirm).toBeEnabled();
    await expect.element(page.getByRole("alertdialog")).toMatchTextContent("Dexcom ONE+");
  });

  describe("usage dates", () => {
    const reason = "The end date is before the start date.";

    it("shows the reason at the end date and offers no save until it is corrected", async () => {
      await render(PatientDeviceManager, { variant: "dialog" });

      await page.getByRole("button", { name: "Add device" }).click();
      const save = page.getByRole("button", { name: "Add Device", exact: true });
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

    it("opens a stored device that ends before it starts, and lets the person correct it", async () => {
      devicesCurrent = [
        makeDevice("11111111-1111-1111-1111-111111111111", {
          startDate: "2026-03-10",
          endDate: "2026-03-09",
        }),
      ];
      await render(PatientDeviceManager, { variant: "dialog" });

      await page.getByRole("button", { name: "Edit device" }).click();
      const save = page.getByRole("button", { name: "Update Device", exact: true });
      await expect.element(page.getByLabelText("End date")).toHaveValue("2026-03-09");
      await expect.element(page.getByText(reason)).toBeVisible();
      await expect.element(save).toBeDisabled();

      await page.getByLabelText("End date").fill("");
      await expect.element(page.getByText(reason)).not.toBeInTheDocument();
      await expect.element(save).toBeEnabled();
    });
  });

  describe("inline variant", () => {
    it("names a device with no manufacturer or model as unknown", async () => {
      devicesCurrent = [
        makeDevice("11111111-1111-1111-1111-111111111111"),
        makeDevice("22222222-2222-2222-2222-222222222222", { manufacturer: null, model: null }),
      ];
      await render(PatientDeviceManager, { variant: "inline" });

      await expect.element(page.getByText("Dexcom G7")).toBeVisible();
      await expect.element(page.getByText("Unknown device")).toBeVisible();
    });

    it("opens the add form with the add button disabled until it is complete", async () => {
      await render(PatientDeviceManager, { variant: "inline" });

      await page.getByRole("button", { name: "Add device" }).click();

      await expect.element(page.getByText("Add a device")).toBeVisible();
      await expect.element(page.getByText("Device category")).toBeVisible();
      await expect.element(page.getByText("AID algorithm")).not.toBeInTheDocument();
      await expect.element(page.getByRole("button", { name: "Add device" })).toBeDisabled();
    });

    it("asks for the AID algorithm once the category is an insulin pump", async () => {
      await render(PatientDeviceManager, { variant: "inline" });

      await page.getByRole("button", { name: "Add device" }).click();
      await page.getByText("Select category").click();
      await page.getByRole("option", { name: "Insulin pump" }).click();

      await expect.element(page.getByText("AID algorithm")).toBeVisible();
      await expect.element(page.getByText("Select algorithm")).toBeVisible();
    });

    it("enables add once category, manufacturer and model are set", async () => {
      catalogCurrent = [
        {
          id: "dexcom-g7",
          name: "Dexcom G7",
          manufacturer: "Dexcom",
          category: "CGM",
          cgm: { hasSeparateTransmitter: false },
        },
      ];
      await render(PatientDeviceManager, { variant: "inline" });

      await page.getByRole("button", { name: "Add device" }).click();
      await page.getByRole("combobox", { name: "Device" }).click();
      await page.getByRole("option", { name: /Dexcom G7/ }).click();

      await expect.element(page.getByLabelText("Manufacturer")).toHaveValue("Dexcom");
      await expect.element(page.getByRole("button", { name: "Add device" })).toBeEnabled();
    });

    it("shows why the server refused the device, and keeps the form", async () => {
      createDevice.mockRejectedValueOnce({
        status: 400,
        body: { message: "That device already exists" },
      });
      catalogCurrent = [
        {
          id: "dexcom-g7",
          name: "Dexcom G7",
          manufacturer: "Dexcom",
          category: "CGM",
          cgm: { hasSeparateTransmitter: false },
        },
      ];
      await render(PatientDeviceManager, { variant: "inline" });

      await page.getByRole("button", { name: "Add device" }).click();
      await page.getByRole("combobox", { name: "Device" }).click();
      await page.getByRole("option", { name: /Dexcom G7/ }).click();
      await page.getByRole("button", { name: "Add device" }).click();

      await expect
        .element(page.getByRole("alert"))
        .toMatchTextContent("That device already exists");
      await expect.element(page.getByLabelText("Manufacturer")).toHaveValue("Dexcom");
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
      devicesCurrent = [makeDevice("d1", { startDate: "2026-11-01", endDate: "2026-12-10" })];
      await render(PatientDeviceManager, { variant: "dialog" });

      await expect.element(page.getByText("From Nov 1, 2026")).toBeVisible();
      await expect.element(page.getByText("Until Dec 10, 2026")).toBeVisible();
    });
  });

  describe("primary CGM", () => {
    const dexcom = "11111111-1111-1111-1111-111111111111";
    const libre = "22222222-2222-2222-2222-222222222222";
    const pump = "33333333-3333-3333-3333-333333333333";

    beforeEach(() => {
      devicesCurrent = [
        makeDevice(dexcom, { deviceCategory: "CGM" }),
        makeDevice(libre, { deviceCategory: "CGM", manufacturer: "Abbott", model: "Libre 3" }),
        makeDevice(pump, {
          deviceCategory: "InsulinPump",
          manufacturer: "Insulet",
          model: "Omnipod",
        }),
      ];
    });

    const moves = (name: string) =>
      page.getByRole("button", { name }).elements() as HTMLButtonElement[];

    it.each(["Sending", "NotInUse"])(
      "shows a reader who cannot change it the primary and no action (%s)",
      async (state) => {
        pageState.data = { effectivePermissions: ["devices.read"] };
        primaryCurrent = { state, patientDeviceId: dexcom, name: "Dexcom G7", cgmsInUse: [libre] };
        await render(PatientDeviceManager, { variant: "dialog" });

        await expect.element(page.getByText("Libre 3")).toBeVisible();
        expect(page.getByText("Primary CGM", { exact: true }).elements()).toHaveLength(
          state === "Sending" ? 1 : 0
        );
        expect(page.getByRole("button").elements()).toHaveLength(0);
      }
    );

    it("names a CGM in use after the reader confirms what changes", async () => {
      primaryCurrent = { state: "None", cgmsInUse: [dexcom, libre] };
      await render(PatientDeviceManager, { variant: "dialog" });
      expect(page.getByRole("button", { name: "Make primary" }).elements()).toHaveLength(2);

      await page.getByRole("button", { name: "Make primary" }).nth(1).click();
      expect(setPrimaryCgm).not.toHaveBeenCalled();
      await page.getByRole("alertdialog").getByRole("button", { name: "Make primary" }).click();

      expect(setPrimaryCgm).toHaveBeenCalledExactlyOnceWith({ patientDeviceId: libre });
      // The summary read after it fails, which is no failure of the naming.
      await expect.element(page.getByRole("alertdialog")).not.toBeInTheDocument();
    });

    it("shows the primary, says when it does not send, and lets no CGM pass it", async () => {
      primaryCurrent = {
        state: "NotSending",
        patientDeviceId: dexcom,
        name: "Dexcom G7",
        cgmsInUse: [dexcom, libre],
      };
      await render(PatientDeviceManager, { variant: "dialog" });

      await expect.element(page.getByText("Primary CGM", { exact: true })).toBeVisible();
      await expect.element(page.getByText("Not sending", { exact: true })).toBeVisible();
      expect(moves("Move device up in priority").map((b) => b.disabled)).toEqual([
        true,
        true,
        false,
      ]);
      expect(moves("Move device down in priority").map((b) => b.disabled)).toEqual([
        true,
        false,
        true,
      ]);

      await page.getByRole("button", { name: "Remove as primary" }).click();
      expect(clearPrimaryCgm).toHaveBeenCalledOnce();
    });

    it("asks which CGM follows a primary that is not in use, and takes none for an answer", async () => {
      primaryCurrent = {
        state: "NotInUse",
        patientDeviceId: dexcom,
        name: "Dexcom G7",
        cgmsInUse: [libre],
      };
      await render(PatientDeviceManager, { variant: "dialog" });

      await expect
        .element(page.getByText("Your primary CGM is not in use: Dexcom G7"))
        .toBeVisible();
      expect(page.getByText("Primary CGM", { exact: true }).elements()).toHaveLength(0);
      expect(moves("Move device up in priority").map((b) => b.disabled)).toEqual([
        true,
        false,
        false,
      ]);

      await page.getByRole("button", { name: "Abbott Libre 3", exact: true }).click();
      await page.getByRole("alertdialog").getByRole("button", { name: "Make primary" }).click();
      expect(setPrimaryCgm).toHaveBeenCalledExactlyOnceWith({ patientDeviceId: libre });

      await page.getByRole("button", { name: "No primary CGM" }).click();
      expect(clearPrimaryCgm).toHaveBeenCalledOnce();
    });
  });
});

describe.each(["inline", "dialog"] as const)("a list that is not read, %s", (variant) => {
  afterEach(() => {
    unread = undefined;
  });

  it("does not say that it is empty while it loads", async () => {
    unread = pendingQuery();
    await render(PatientDeviceManager, { variant });

    await expect.element(page.getByRole("status", { name: "Loading" })).toBeVisible();
    expect(page.getByText(/devices added yet/).elements()).toHaveLength(0);
  });

  it("says that it could not be read after a failure", async () => {
    unread = remoteQueryError(new Error("no answer"));
    await render(PatientDeviceManager, { variant });

    await expect.element(page.getByText(/Could not load the devices/)).toBeVisible();
    expect(page.getByText(/devices added yet/).elements()).toHaveLength(0);
  });

  it("keeps the list when only a later read failed", async () => {
    unread = remoteQuery(() => [makeDevice("d1")], { error: () => new Error("no answer") });
    await render(PatientDeviceManager, { variant });

    await expect.element(page.getByText(/G7/).first()).toBeVisible();
    expect(page.getByText(/Could not load/).elements()).toHaveLength(0);
  });
});
