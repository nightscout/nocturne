import { page } from "vitest/browser";
import { dragOver } from "#lib/test-utils/drag.js";
import { markedBy } from "#lib/test-utils/forced-colors.js";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { updatedBy } from "#lib/test-stubs/remote-resource.js";
import { renderDialog } from "#lib/test-utils/overlay-focus.js";
import type { ComponentProps } from "svelte";
import type { SupportReporterResponse } from "@nocturne/api-client";

const { submitted, fallbackAsked, reporterAsked, configRefreshed } = vi.hoisted(() => ({
  configRefreshed: vi.fn(),
  submitted: vi.fn(),
  fallbackAsked: vi.fn(),
  reporterAsked: vi.fn(),
}));

let reporter: SupportReporterResponse;
let fallbackRefusal: unknown;
let reporterRefusal: unknown;

vi.mock("#lib/api/support.remote.js", async () => {
  const stubs = await import("#lib/test-stubs/remote-resource.js");
  return {
    submitIssue: stubs.remoteForm((data: never) => submitted(data)),
    getFallbackUrl: (request: unknown) => {
      fallbackAsked(request);
      return fallbackRefusal
        ? stubs.remoteQueryError(fallbackRefusal)
        : stubs.remoteQuery(() => ({ url: "https://github.example/new" }));
    },
    getSupportConfig: () => stubs.remoteQuery(() => ({}), { refresh: () => configRefreshed() }),
    getSupportDiagnostics: () => stubs.remoteQuery(() => ({})),
    getSupportReporter: () => {
      reporterAsked();
      return reporterRefusal
        ? stubs.remoteQueryError(reporterRefusal)
        : stubs.remoteQuery(() => reporter);
    },
  };
});

const { submitIssue } = await import("#lib/api/support.remote.js");
const { default: IssueCreatorDialog } = await import("./IssueCreatorDialog.svelte");

const ada: SupportReporterResponse = {
  identified: true,
  accountId: "account-1",
  name: "Ada Example",
  email: "ada@example.test",
  emailConfirmed: true,
  site: "ada-site",
};

const sentNotice = () => page.getByText(/Your name, email address and site are sent/);
const contactField = () => page.getByRole("textbox", { name: "Email for replies (optional)" });
const previewButton = () => page.getByRole("button", { name: "Preview issue" });

/** Opens the bug form with the settings of the server read, unless `props` says otherwise. */
function show(props: Partial<ComponentProps<typeof IssueCreatorDialog>> = {}) {
  return renderDialog(IssueCreatorDialog, {
    open: true,
    template: "bug",
    supportConfigRead: true,
    ...props,
  });
}

async function fillIn() {
  await page.getByRole("textbox", { name: "Title *" }).fill("Chart is blank");
  await page.getByRole("textbox", { name: "Description *" }).fill("No readings.");
}

async function send() {
  await previewButton().click();
  await page.getByRole("button", { name: "Submit issue" }).click();
}

describe("IssueCreatorDialog", () => {
  beforeEach(() => {
    reporter = ada;
    submitted
      .mockReset()
      .mockResolvedValue({ issueNumber: 12, issueUrl: "https://git.example/12" });
    fallbackAsked.mockReset();
    reporterAsked.mockReset();
    configRefreshed.mockReset();
    fallbackRefusal = undefined;
    reporterRefusal = undefined;
    vi.spyOn(window, "open").mockReturnValue(null);
  });

  afterEach(() => vi.restoreAllMocks());

  it("says the report is public, and names nobody, when the server does not share reporters", async () => {
    await show();

    await expect.element(page.getByText(/filed as a public issue on GitHub/)).toBeVisible();
    expect(sentNotice().query()).toBeNull();
    expect(reporterAsked).not.toHaveBeenCalled();

    await fillIn();
    await send();

    await vi.waitFor(() => expect(submitted).toHaveBeenCalledOnce());
    expect(submitted.mock.calls[0][0]).not.toHaveProperty("shownAccountId");
  });

  it("shows the person what is sent about them, on the form and on the preview", async () => {
    await show({ reporterShared: true });

    await expect.element(sentNotice()).toBeVisible();
    await expect.element(page.getByText("ada@example.test")).toBeVisible();
    expect(page.getByText(/filed as a public issue on GitHub/).query()).toBeNull();
    expect(contactField().query()).toBeNull();

    await fillIn();
    await previewButton().click();

    await expect.element(sentNotice()).toBeVisible();
    await expect.element(page.getByText("ada-site")).toBeVisible();
  });

  it("says whose details it showed, and links to no private issue", async () => {
    await show({ reporterShared: true });

    await fillIn();
    await send();

    await expect.element(page.getByText(/submitted to the support team/)).toBeVisible();
    expect(submitted.mock.calls[0][0]).toMatchObject({ shownAccountId: "account-1" });
    expect(page.getByRole("link", { name: "View on GitHub" }).query()).toBeNull();
  });

  it("takes an address for replies when the account has no confirmed one", async () => {
    reporter = { ...ada, emailConfirmed: false };
    await show({ reporterShared: true });

    await fillIn();
    await contactField().fill("not an address");
    await expect.element(previewButton()).toBeDisabled();
    await contactField().fill("typed@example.test");
    await send();

    await vi.waitFor(() => expect(submitted).toHaveBeenCalledOnce());
    expect(submitted.mock.calls[0][0]).toMatchObject({ contactEmail: "typed@example.test" });
  });

  it("says that nothing about the person is sent when the session is not their own sign-in", async () => {
    reporter = { identified: false };
    await show({ reporterShared: true });

    await expect.element(page.getByText(/Your name and email address are not sent/)).toBeVisible();
    expect(sentNotice().query()).toBeNull();
    expect(contactField().query()).toBeNull();

    await fillIn();
    await send();

    await vi.waitFor(() => expect(submitted).toHaveBeenCalledOnce());
    expect(submitted.mock.calls[0][0]).not.toHaveProperty("shownAccountId");
  });

  it("promises no name, and shares none, when it could not read the account", async () => {
    reporterRefusal = { status: 500 };
    await show({ reporterShared: true });

    await expect.element(page.getByText(/sent only if they are shown here/)).toBeVisible();
    expect(sentNotice().query()).toBeNull();

    await fillIn();
    await send();

    await vi.waitFor(() => expect(submitted).toHaveBeenCalledOnce());
    expect(submitted.mock.calls[0][0]).not.toHaveProperty("shownAccountId");
  });

  it("keeps the person out of the public GitHub form it opens when sending fails", async () => {
    reporter = { ...ada, emailConfirmed: false };
    submitted.mockRejectedValue(new Error("502"));
    await show({ reporterShared: true });

    await fillIn();
    await contactField().fill("typed@example.test");
    await send();

    await vi.waitFor(() => expect(fallbackAsked).toHaveBeenCalledOnce());
    const asked = JSON.stringify(fallbackAsked.mock.calls[0][0]);
    expect(asked).toContain("No readings.");
    for (const secret of ["Ada Example", "ada@example.test", "typed@example.test", "ada-site"]) {
      expect(asked).not.toContain(secret);
    }
    await vi.waitFor(() => expect(window.open).toHaveBeenCalledOnce());
  });

  it("gives the support address and the report, and opens no GitHub page, where the server has one", async () => {
    submitted.mockRejectedValue(new Error("502"));
    await show({ reporterShared: true, supportContactEmail: "help@example.test" });
    expect(page.getByText(/public GitHub form/).query()).toBeNull();

    await fillIn();
    await send();

    await expect.element(page.getByText("help@example.test")).toBeVisible();
    await expect.element(page.getByRole("button", { name: "Copy report" })).toBeVisible();
    const href = page.getByRole("link", { name: "Open email" }).element().getAttribute("href")!;
    expect(href).toMatch(/^mailto:help@example\.test\?/);
    expect(decodeURIComponent(href)).toContain("No readings.");
    expect(page.getByText(/GitHub/).query()).toBeNull();
    expect(fallbackAsked).not.toHaveBeenCalled();
    expect(window.open).not.toHaveBeenCalled();

    await page.getByRole("button", { name: "Back" }).click();
    await expect.element(page.getByText("No readings.")).toBeVisible();
  });

  it("reads the support address again, and opens no GitHub page, when the API refuses the public link", async () => {
    submitted.mockRejectedValue(new Error("502"));
    fallbackRefusal = { status: 404 };
    await show();

    await fillIn();
    await send();

    await vi.waitFor(() => expect(configRefreshed).toHaveBeenCalledOnce());
    expect(window.open).not.toHaveBeenCalled();
  });

  it("opens no GitHub page and does not say where the report goes while the settings are unread", async () => {
    submitted.mockRejectedValue(new Error("502"));
    fallbackRefusal = { status: 500 };
    await show({ supportConfigRead: false });
    expect(page.getByText(/GitHub/).query()).toBeNull();
    expect(page.getByText(/support team/).query()).toBeNull();

    await fillIn();
    await send();

    await vi.waitFor(() => expect(configRefreshed).toHaveBeenCalledOnce());
    await expect.element(page.getByRole("button", { name: "Copy report" })).toBeVisible();
    expect(page.getByText(/GitHub/).query()).toBeNull();
    expect(fallbackAsked).not.toHaveBeenCalled();
    expect(window.open).not.toHaveBeenCalled();

    await page.getByRole("button", { name: "Back" }).click();
    await expect.element(page.getByRole("button", { name: "Submit issue" })).toBeEnabled();
  });

  it("does not link a sent report to GitHub while the settings are unread", async () => {
    await show({ supportConfigRead: false });

    await fillIn();
    await send();

    await expect.element(page.getByText("Your report was sent.")).toBeVisible();
    expect(page.getByText(/GitHub/).query()).toBeNull();
  });

  it("keeps the draft when the session has expired, and opens no other page", async () => {
    submitted.mockResolvedValue({ signedOut: true });
    const submitsBefore = updatedBy(submitIssue).length;
    await show();

    await fillIn();
    await send();

    await expect.element(page.getByText(/You are signed out/)).toBeVisible();
    await expect.element(page.getByRole("button", { name: "Copy report" })).toBeVisible();
    expect(fallbackAsked).not.toHaveBeenCalled();
    expect(window.open).not.toHaveBeenCalled();
    // Without this the page would refresh its queries, and an expired session leaves the page.
    expect(updatedBy(submitIssue)).toHaveLength(submitsBefore + 1);

    await page.getByRole("button", { name: "Back" }).click();
    await expect.element(page.getByText("No readings.")).toBeVisible();
  });

  it("marks the place for images while one is held over it, with forced colors", async () => {
    await show();
    const place = page.getByRole("button", { name: /Drop images here/ });
    await expect.element(place).toBeVisible();
    place.element().scrollIntoView({ block: "center" });

    expect(await markedBy(place.element(), () => dragOver(place.element()))).toBeGreaterThan(1);
  });
});
