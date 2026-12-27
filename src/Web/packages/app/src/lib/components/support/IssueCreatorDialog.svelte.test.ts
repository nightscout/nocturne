import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { SupportReporterResponse } from "@nocturne/api-client";

const { submitted, fallbackAsked, reporterAsked, configRefreshed } = vi.hoisted(() => ({
  configRefreshed: vi.fn(),
  submitted: vi.fn(),
  fallbackAsked: vi.fn(),
  reporterAsked: vi.fn(),
}));

let reporter: SupportReporterResponse;
let fallbackRefusal: unknown;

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
      return stubs.remoteQuery(() => reporter);
    },
  };
});

const { default: IssueCreatorDialog } = await import("./IssueCreatorDialog.svelte");

const ada: SupportReporterResponse = {
  identified: true,
  name: "Ada Example",
  email: "ada@example.test",
  emailConfirmed: true,
  site: "ada-site",
};

const sentNotice = () => page.getByText(/Your name, email address and site are sent/);
const contactField = () => page.getByRole("textbox", { name: "Email for replies (optional)" });
const previewButton = () => page.getByRole("button", { name: "Preview issue" });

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
    vi.spyOn(window, "open").mockReturnValue(null);
  });

  afterEach(() => vi.restoreAllMocks());

  it("says the report is public, and names nobody, when the server does not share reporters", async () => {
    await render(IssueCreatorDialog, { open: true, template: "bug" });

    await expect.element(page.getByText(/filed as a public issue on GitHub/)).toBeVisible();
    expect(sentNotice().query()).toBeNull();
    expect(reporterAsked).not.toHaveBeenCalled();

    await fillIn();
    await send();

    await vi.waitFor(() => expect(submitted).toHaveBeenCalledOnce());
    expect(submitted.mock.calls[0][0]).not.toHaveProperty("shareReporter");
  });

  it("shows the person what is sent about them, on the form and on the preview", async () => {
    await render(IssueCreatorDialog, { open: true, template: "bug", reporterShared: true });

    await expect.element(sentNotice()).toBeVisible();
    await expect.element(page.getByText("ada@example.test")).toBeVisible();
    expect(page.getByText(/filed as a public issue on GitHub/).query()).toBeNull();
    expect(contactField().query()).toBeNull();

    await fillIn();
    await previewButton().click();

    await expect.element(sentNotice()).toBeVisible();
    await expect.element(page.getByText("ada-site")).toBeVisible();
  });

  it("sends the notice it gave, and links to no private issue", async () => {
    await render(IssueCreatorDialog, { open: true, template: "bug", reporterShared: true });

    await fillIn();
    await send();

    await expect.element(page.getByText(/submitted to the support team/)).toBeVisible();
    expect(submitted.mock.calls[0][0]).toMatchObject({ shareReporter: "true" });
    expect(page.getByRole("link", { name: "View on GitHub" }).query()).toBeNull();
  });

  it("takes an address for replies when the account has no confirmed one", async () => {
    reporter = { ...ada, emailConfirmed: false };
    await render(IssueCreatorDialog, { open: true, template: "bug", reporterShared: true });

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
    await render(IssueCreatorDialog, { open: true, template: "bug", reporterShared: true });

    await expect.element(page.getByText(/Your name and email address are not sent/)).toBeVisible();
    expect(sentNotice().query()).toBeNull();
    expect(contactField().query()).toBeNull();
  });

  it("keeps the person out of the public GitHub form it opens when sending fails", async () => {
    reporter = { ...ada, emailConfirmed: false };
    submitted.mockRejectedValue(new Error("502"));
    await render(IssueCreatorDialog, { open: true, template: "bug", reporterShared: true });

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
    await render(IssueCreatorDialog, {
      open: true,
      template: "bug",
      reporterShared: true,
      supportContactEmail: "help@example.test",
    });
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
    await render(IssueCreatorDialog, { open: true, template: "bug" });

    await fillIn();
    await send();

    await vi.waitFor(() => expect(configRefreshed).toHaveBeenCalledOnce());
    expect(window.open).not.toHaveBeenCalled();
  });
});
